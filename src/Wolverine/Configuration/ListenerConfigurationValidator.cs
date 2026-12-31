using JasperFx;
using Microsoft.Extensions.Logging;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Stub;

namespace Wolverine.Configuration;

internal enum ListenerConfigurationSeverity
{
    /// <summary>
    /// The setting is inert, but the endpoint still does something reasonable. Log and carry on.
    /// </summary>
    Warning,

    /// <summary>
    /// The setting asked for a processing guarantee the endpoint's mode cannot deliver. Refuse to start.
    /// </summary>
    Fatal
}

internal record ListenerConfigurationProblem(
    Endpoint Endpoint,
    ListenerConfigurationSeverity Severity,
    string Message);

/// <summary>
/// GH-3712. Several listener configuration combinations used to be accepted in silence and then do
/// nothing at runtime -- most damagingly <c>ProcessInline()</c> together with
/// <c>PartitionProcessingByGroupId()</c>, which reads as "messages sharing a group id never run
/// concurrently" and delivered no such thing. Everything Wolverine's Inline listening path ignores is
/// enumerated here so a misconfiguration is either refused at bootstrap or said out loud in the log.
/// </summary>
internal static class ListenerConfigurationValidator
{
    /// <summary>
    /// Validate every listening endpoint, logging the warnings and throwing on the first fatal problem.
    /// Expects the endpoints to have already been compiled, so that endpoint policies and delayed
    /// configuration have had their say about the final mode.
    /// </summary>
    /// <param name="requeuePoliciesConfigured">
    /// GH-4060. True when the application configured any error handling that hands a failed message back to its
    /// listener for redelivery. Failure policies live on the handler graph rather than on an endpoint, so the
    /// endpoint-scoped checks below cannot work this out for themselves and it is computed once by the caller.
    /// </param>
    /// <param name="pausePoliciesConfigured">
    /// True when any error policy pauses the listener with AndPauseProcessing(). Like the requeue policies, these live
    /// on the handler graph and are computed once by the caller.
    /// </param>
    /// <param name="hasMessageStore">
    /// False when the application has no message store at all, so a durable inbox would store nothing. Like the
    /// policies above, it is not the endpoint's to know, and is computed once by the caller.
    /// </param>
    internal static void AssertValid(IEnumerable<Endpoint> endpoints, ILogger? logger,
        bool requeuePoliciesConfigured = false, bool pausePoliciesConfigured = false, bool hasMessageStore = true,
        bool batchesMessages = false)
    {
        endpoints = endpoints.ToArray();
        var problems = endpoints.SelectMany(x => Validate(x, requeuePoliciesConfigured, hasMessageStore, batchesMessages)).ToArray();

        if (pausePoliciesConfigured)
        {
            var warning = PausePolicyWarning(endpoints);
            if (warning != null)
            {
                logger?.LogWarning(warning);
            }
        }

        foreach (var problem in problems.Where(x => x.Severity == ListenerConfigurationSeverity.Warning))
        {
            logger?.LogWarning(problem.Message);
        }

        var fatal = problems.FirstOrDefault(x => x.Severity == ListenerConfigurationSeverity.Fatal);
        if (fatal != null)
        {
            throw new InvalidListenerConfigurationException(fatal.Message);
        }
    }

    /// <summary>
    /// GH-6872. AndPauseProcessing() on an error policy pauses the listener the failed message came from. A buffered local
    /// queue has nothing to pause: its pause is a no-op, so the queue kept handling (and failing) every message while
    /// the policy read as though it would stop. An error policy belongs to a handler chain or to the whole
    /// application, not to a queue, and local queues are buffered by default, so this is one warning that names the
    /// queues rather than a refusal to start or a warning per queue.
    /// </summary>
    internal static string? PausePolicyWarning(IEnumerable<Endpoint> endpoints)
    {
        var queues = endpoints
            .OfType<LocalQueue>()
            .Where(x => x.Role == EndpointRole.Application && x.Mode != EndpointMode.Durable)
            .Select(x => x.EndpointName)
            .OrderBy(x => x)
            .ToArray();

        if (queues.Length == 0)
        {
            return null;
        }

        return "An error policy uses AndPauseProcessing(), which cannot pause a local queue that is not durable: " +
               "a message that fails in one of these queues still gets the rest of its policy (the requeue, the retry), " +
               "but the queue keeps processing. " +
               $"Local queues that will not pause: {string.Join(", ", queues.Select(x => $"'{x}'"))}. " +
               "Add UseDurableInbox() to a queue that should pause, or opts.Policies.UseDurableLocalQueues() for all of " +
               "them. Listeners on a message broker pause in every mode.";
    }

    internal static IEnumerable<ListenerConfigurationProblem> Validate(Endpoint endpoint,
        bool requeuePoliciesConfigured = false, bool hasMessageStore = true, bool batchesMessages = false)
    {
        if (!endpoint.IsListener && endpoint is not LocalQueue)
        {
            yield break;
        }

        // A durable broker listener without a message store writes every message to NullMessageStore, which keeps
        // nothing, and then settles the delivery with its broker as though the message were safe in the inbox. A crash
        // or restart loses whatever had not been handled yet, which is the one thing the durable inbox promises not to
        // do. Local queues are exempt: DurableLocalQueue already handles a missing store. So are Wolverine's own system
        // endpoints, whose mode is not the application's choice, and the stub transport's built-in reply listener, which
        // every application has and which no broker delivers to. And so is any listener under a durability mode that never
        // starts one (Serverless, ServerlessWithOutbox, MediatorOnly; GH-6560): nothing is acknowledged to a broker there.
        // ServerlessWithOutbox makes every endpoint Durable, so without this it refused every listener it would never start
        if (!hasMessageStore && endpoint.Mode == EndpointMode.Durable && endpoint is not LocalQueue &&
            endpoint.Role == EndpointRole.Application && !isTheStubReplyListener(endpoint) && !endpoint.listenersNeverStart)
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Fatal,
                $"Refused listener configuration for {describe(endpoint)}: it uses the durable inbox -- UseDurableInbox(), " +
                "or a policy such as UseDurableInboxOnAllListeners() -- but the application has no message store. Without " +
                "one the inbox stores nothing, while the listener still acknowledges each message to its broker as soon as " +
                "it is \"stored\", so a crash or restart loses every message that had not been handled yet. Configure a " +
                "message store, for example PersistMessagesWithPostgresql(), PersistMessagesWithSqlServer() or Marten's " +
                "IntegrateWithWolverine(), or use BufferedInMemory() or ProcessInline() if this listener does not need the " +
                "durable inbox.");
        }

        // GH-4047. Transport-specific constraints first, and deliberately outside the Inline-only gate below: they
        // are about combinations no core rule can see, and the Pulsar one they were added for is about NativeAck.
        foreach (var message in endpoint.validateModeConfiguration())
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Fatal, message);
        }

        // GH-5809. And the transport-specific warnings, over the same final state
        foreach (var message in endpoint.listenerConfigurationWarnings())
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning, message);
        }

        // GH-4060. Deliberately ahead of the Inline-only gate below: a listener with no cursor to redeliver from
        // ignores requeue policies in EVERY mode, not just Inline.
        if (requeuePoliciesConfigured && !endpoint.supportsRedelivery)
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Ignored listener configuration for {describe(endpoint)}: this listener reads through an ephemeral, " +
                "non-durable cursor -- Pulsar's TailFromLatest() is the one transport feature that does this today -- so it " +
                "has nothing to redeliver a message from. Requeue(), RequeueIndefinitely(), PauseThenRequeue() and " +
                "MaximumAttempts() all resolve to DeferAsync(), which is necessarily a no-op here: a message that fails its " +
                "handler is dropped rather than retried, and no error is raised. Error handling that never leaves the " +
                "process still works -- RetryTimes(), RetryWithCooldown() and ScheduleRetry() all run normally -- and a " +
                "configured message store still captures the failure in the durable dead letter table. Use those instead, " +
                "or drop TailFromLatest() for an ordinary subscription if these messages are ones you cannot afford to lose.");
        }

        // GH-3710. The in-memory guard applies to every non-durable listening mode, so this check sits
        // ahead of the Inline-only block below.
        if (endpoint.InMemoryIdempotency != null)
        {
            if (endpoint.Mode == EndpointMode.Durable)
            {
                yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                    $"Ignored listener configuration for {describe(endpoint)}: WithInMemoryIdempotency() was configured on a " +
                    "durable endpoint, and Wolverine has not built the guard. The durable inbox already rejects a duplicate " +
                    "message id on the primary key of the incoming table, across restarts and across every node -- which is " +
                    "strictly stronger than an in-memory, per-process guard. Remove WithInMemoryIdempotency(), or remove " +
                    "UseDurableInbox() if what you wanted was best-effort dedup without a database.");
            }
            else if (endpoint is LocalQueue)
            {
                yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                    $"Ignored listener configuration for {describe(endpoint)}: WithInMemoryIdempotency() was configured on a " +
                    "local queue. The guard deduplicates redeliveries from a message broker, and nothing is ever redelivered " +
                    "to a local queue -- its messages are enqueued from inside this same process.");
            }
        }

        // GH-4410. Only DurableLocalQueue ever builds a CircuitBreaker from these options; a BufferedLocalQueue
        // never counts a failure against them, and its IListenerCircuit pause/restart members are no-ops. The
        // setting used to be accepted here and then do nothing at all, so the queue kept processing -- and
        // failing -- every message while the application believed it would pause. An Inline local queue is
        // already refused below, so only the buffered case needs saying here.
        if (endpoint is LocalQueue && endpoint.CircuitBreakerOptions != null &&
            endpoint.Mode == EndpointMode.BufferedInMemory)
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Fatal,
                $"Invalid listener configuration for {describe(endpoint)}: CircuitBreaker() was configured on a buffered, " +
                "non-durable local queue. A local queue's circuit breaker only exists when the queue is durable -- a buffered " +
                "local queue never counts failures against it and cannot pause, so it would keep processing (and failing) every " +
                "message rather than stopping. Add UseDurableInbox() to this queue, or opts.Policies.UseDurableLocalQueues() for " +
                "all of them, or remove CircuitBreaker().");
        }

        // GH-7134. A slot of a global partitioned topology hands its messages to its companion local queue, and they run
        // in that queue's pipeline, so a circuit breaker counts their failures only there. One on the slot never trips.
        // A warning, not a refusal, and the breaker is not passed on: that would start pausing slots on an upgrade
        if (endpoint.GlobalPartitionLocalQueueUri is { } companion && endpoint.CircuitBreakerOptions != null)
        {
            var queueName = companion.Host;
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Ignored listener configuration for {describe(endpoint)}: CircuitBreaker() was configured on a slot of a " +
                "global partitioned topology. The slot hands its messages to its companion local queue " +
                $"'{queueName}', and they run there, so this circuit breaker never counts a failure and never pauses " +
                "anything. Configure the circuit breaker on the companion local queue instead: " +
                $"opts.LocalQueue(\"{queueName}\").CircuitBreaker(...), and the same for the other slots' queues.");
        }

        // GH-4059. Mode is ONE property governing both directions, so on any transport where publishing and
        // listening resolve to the same Endpoint object -- a RabbitMQ queue, a Redis stream, a Pulsar topic --
        // whichever side's delayed configuration is applied last wins and the other side's request vanishes
        // without a word. Two people hit this independently within an hour while building the Redis Streams
        // and Pulsar transports (#4046, #4047).
        //
        // A warning rather than a refusal, deliberately. "Send inline, receive durably" is a coherent thing
        // to want, and with a single Mode property Wolverine cannot express it -- so throwing would refuse a
        // configuration that is meaningful rather than mistaken, with no remedy but to give one of them up.
        // Separating the two into a distinct SendingMode is the real fix and needs its own migration story.
        if (endpoint.ListenerRequestedMode is { } listenerMode
            && endpoint.SubscriberRequestedMode is { } subscriberMode
            && listenerMode != subscriberMode)
        {
            var loser = endpoint.Mode == listenerMode ? subscriberMode : listenerMode;
            var losingSide = endpoint.Mode == listenerMode ? "publishing" : "listening";

            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Conflicting endpoint mode for {describe(endpoint)}: the listening side asked for " +
                $"{listenerMode} and the publishing side asked for {subscriberMode}. This endpoint is both, and " +
                $"EndpointMode is a single property covering both directions, so only one request can survive: " +
                $"Wolverine is running it as {endpoint.Mode} and the {losingSide} side's {loser} was discarded. " +
                "Which one wins depends on the order Wolverine applies the two configuration blocks, so this is " +
                "not stable across changes elsewhere. Configure the mode on one side only, or split the " +
                "publishing and listening sides onto separate endpoints if they genuinely need different modes.");
        }

        // GH-7118. The broker stops delivering at its own limit, so nothing reads these. Unless the application batches
        // messages: then they limit how many of them wait in batches
        if (endpoint.Mode == EndpointMode.NativeAck && endpoint.BufferingLimitsAreExplicit && !batchesMessages &&
            !endpoint.ShouldEnforceBackPressure())
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Ignored listener configuration for {describe(endpoint)}: BufferingLimits were configured on an endpoint that uses " +
                "ProcessInParallelWithNativeAcks(), and its broker limits the unacknowledged messages itself, so these limits do nothing. " +
                "Set the broker's limit instead: PreFetchCount on RabbitMQ, PrefetchCount on Azure Service Bus, MaxAckPending on NATS " +
                "JetStream, MaxOutstandingMessages on Google Cloud Pub/Sub.");
        }

        if (endpoint.Mode != EndpointMode.Inline)
        {
            yield break;
        }

        // NativeAck reaches none of the checks below and must not: partitioned processing plus real parallelism
        // is the entire point of that mode. It is Inline -- and only Inline -- that has no execution block.
        var name = describe(endpoint);

        if (endpoint is LocalQueue)
        {
            // GH-4022. ListenerConfiguration.ProcessInline() refuses this eagerly, but only when it was handed the
            // queue itself. LocalQueueFor<T>()/IConfigureLocalQueue resolve their queue lazily through
            // LocalTransport.ConfigureQueueFor(), so the eager guard cannot see a LocalQueue there and the
            // mode is not settled until Compile(). Catch that path here instead of at LocalQueue.BuildAgent(),
            // which does not run until something first sends to the queue.
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Fatal,
                $"Invalid listener configuration for {name}: ProcessInline() was configured on a local queue. Inline means " +
                "\"execute the message on the transport's own listening callback instead of queueing it\", and a local queue has no " +
                "transport listener -- the queue itself is Wolverine's local execution block, so there would be nothing left to run " +
                "the message. Use BufferedInMemory() (the default for a local queue) or UseDurableInbox(), plus Sequential() if what " +
                "you wanted was one message at a time.");

            // Everything below is about settings an Inline endpoint merely ignores. This queue is not
            // going to start at all, so there is no point piling warnings on top of the reason why.
            yield break;
        }

        if (endpoint.GroupShardingSlotNumber.HasValue)
        {
            // GH-4059. Who actually asked for Inline decides what the remedy is. When a sending-side SendInline()
            // overwrote the listener's own mode, telling the reader to "use ProcessInParallelWithNativeAcks()
            // instead of ProcessInline()" sends them looking for a ProcessInline() call they never wrote -- and if
            // their listener already said ProcessInParallelWithNativeAcks(), as the report in #4059 did, the advice
            // is to make a change they have made already.
            var imposedBySender = endpoint.SubscriberRequestedMode == EndpointMode.Inline
                                  && endpoint.ListenerRequestedMode is { } requested
                                  && requested != EndpointMode.Inline;

            var remedy = imposedBySender
                ? $"Nothing on the listening side asked for Inline: a SendInline() on the PUBLISHING side of this same " +
                  $"endpoint overwrote the {endpoint.ListenerRequestedMode} the listener asked for, because EndpointMode is " +
                  "a single property covering both directions. Remove SendInline() from the publishing rule for this " +
                  "endpoint -- BufferedInMemory() or UseDurableOutbox() on the sending side leave the listener's mode " +
                  "alone -- or split publishing and listening onto separate endpoints."
                : "If you want partitioned processing AND native broker acks, use ProcessInParallelWithNativeAcks() " +
                  "instead of ProcessInline() -- that mode exists for exactly this combination (GH-3708). Otherwise use " +
                  "BufferedInMemory() or UseDurableInbox(), or remove PartitionProcessingByGroupId() from this endpoint.";

            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Fatal,
                $"Invalid listener configuration for {name}: PartitionProcessingByGroupId() was configured on an Inline endpoint. " +
                "Partitioned processing is implemented by Wolverine's local execution block, and an Inline endpoint executes each message " +
                "directly on the transport's listening callback without one -- so the group id ordering guarantee would silently not exist. " +
                remedy);
        }

        if (endpoint.DiscardedMaxDegreeOfParallelism is { } discarded)
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Ignored listener configuration for {name}: a maximum parallelism of {discarded} was configured on an Inline endpoint, " +
                "and Wolverine has reset it to 1. MaximumParallelMessages(), Sequential(), ExclusiveNodeWithParallelism() and " +
                "ExclusiveNodeWithSessionOrdering() all size Wolverine's local execution block, which an Inline endpoint does not have. " +
                "How many messages an Inline listener handles at once is decided by the transport's own listener (for example RabbitMQ's " +
                "ConsumerDispatchConcurrency). Use BufferedInMemory() or UseDurableInbox() if you want Wolverine to govern the parallelism.");
        }

        // GH-7118: on an Inline endpoint they still limit how many messages wait in batches
        if (endpoint.BufferingLimitsAreExplicit && !batchesMessages)
        {
            yield return new ListenerConfigurationProblem(endpoint, ListenerConfigurationSeverity.Warning,
                $"Ignored listener configuration for {name}: BufferingLimits were configured on an Inline endpoint. Back pressure is applied " +
                "by counting messages queued in Wolverine's local execution block, so an Inline endpoint never starts a BackPressureAgent " +
                "and these limits do nothing. Use BufferedInMemory(limits) or UseDurableInbox(limits) if you want back pressure.");
        }
    }

    private static bool isTheStubReplyListener(Endpoint endpoint)
    {
        return endpoint is StubEndpoint && endpoint.EndpointName == TransportConstants.Replies;
    }

    private static string describe(Endpoint endpoint)
    {
        return endpoint.EndpointName == endpoint.Uri.ToString()
            ? $"endpoint '{endpoint.Uri}'"
            : $"endpoint '{endpoint.EndpointName}' ({endpoint.Uri})";
    }
}

/// <summary>
/// GH-3712. Thrown at bootstrap when a listening endpoint's configuration asks for a processing
/// guarantee that its <see cref="EndpointMode"/> cannot deliver.
/// </summary>
public class InvalidListenerConfigurationException : Exception
{
    public InvalidListenerConfigurationException(string message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-listener-configuration-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
