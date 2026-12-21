using System.Globalization;
using System.Text;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.Bobcat;

// GH-6688: the vocabulary of delivery -- how often a send to a stubbed broker was attempted, what is left in the
// durable outbox, and a raw payload received through a listener's own mapper -- found missing in the Wolverine 7.2
// rehearsal, where a sending-failure spec proved its retries by elapsed time and its outbox by raw SQL, and a contract
// test re-created the Kafka raw JSON mapper by hand.
public partial class WolverineScenario
{
    // GH-6720: an awaitable step with no Event Model role of its own carries [EventModelRole(SliceRole.Document, ...)].
    // A Document role reaches only the specification's resolved types (no slot on a slice, nothing on its body), and
    // it is what makes BOBCAT043 report a forgotten await on Bobcat 1.5.0, which does not read [StepText] as a step
    // yet (bobcat#973). The run-time rendering is [StepText]'s and is unchanged; a [Then] would record every call twice.

    // The latest send attempt to a stubbed endpoint when the last act began: the act's attempts are the ones after it
    private long _sendAttemptMark;

    // The latest attempt the Send attempts report already lists, so a second step does not list the same ones again
    private long _reportedSendAttempt;

    private static readonly TimeSpan SendAttemptsQuietPeriod = TimeSpan.FromMilliseconds(500);

    // Taken by every act before it dispatches. Zero when the transports are not stubbed, which records nothing
    private void markSendAttempts()
    {
        var options = Services.GetService<IWolverineRuntime>()?.Options;
        _sendAttemptMark = options is { ExternalTransportsAreStubbed: true } ? options.StubbedSends.LastSequence : 0;
    }

    // ---- send attempts ------------------------------------------------------------------------------------------

    /// <summary>
    /// GH-6688. Since the last act began, sending to the stubbed endpoint <paramref name="destination" /> was attempted
    /// exactly <paramref name="count" /> times: the first send and every retry, whatever ran the retry -- a sending
    /// failure rule from <c>ConfigureSending(...)</c>, the sending agent, the durable outbox. Reads "sending to
    /// kafka://topic/published-carts is attempted 4 times". Made to fail with <c>SimulateSendFailures(destination)</c>
    /// or <c>StubAllExternalTransports(x =&gt; x.FailSendsTo(destination))</c>, it proves how many times a sending
    /// failure rule retried before it gave up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Retries outlive the act: a sending failure rule retries after its cooldowns, while the act's tracked session ends
    /// once the message is sent. So the step waits, up to <see cref="EventuallyTimeout" />, for the attempts to reach
    /// <paramref name="count" />, and then, when the last attempt failed, for half a second without another one, so a
    /// retry too many is counted too.
    /// </para>
    /// <para>
    /// Only a stubbed external endpoint records its attempts -- <c>opts.StubAllExternalTransports()</c> or
    /// <c>services.DisableAllExternalWolverineTransports()</c>. On a host that sends to real brokers the step fails
    /// saying so. Every attempt the step saw is listed in the Send attempts report.
    /// </para>
    /// </remarks>
    /// <param name="destination">The stubbed endpoint, as its <see cref="Uri" />: <c>kafka://topic/published-carts</c>.</param>
    /// <param name="count">How many attempts, the first send included.</param>
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(Uri destination, int count)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        var text = $"sending to {destination} is attempted {times(count)}";
        return inStep(ScenarioRecorder.Step("Then", text), async () =>
        {
            if (!acted)
            {
                Verdicts.Fail($"Expected sending to {destination} to be attempted {times(count)}, but no act has run.");
                return;
            }

            var options = Services.GetRequiredService<IWolverineRuntime>().Options;
            if (!options.ExternalTransportsAreStubbed)
            {
                Verdicts.Fail($"Expected sending to {destination} to be attempted {times(count)}, but only a stubbed " +
                              "external endpoint records its send attempts, and this application sends to real brokers. " +
                              "Stub them with opts.StubAllExternalTransports() or services.DisableAllExternalWolverineTransports().");
                return;
            }

            var sends = options.StubbedSends;
            var mark = root._sendAttemptMark;
            var attempts = await settledAttemptsAsync(sends, mark, destination, count);
            reportSendAttempts(sends, mark);

            Verdicts.Check("attempts", attempts.Count, count);
            if (attempts.Count == count) return;

            var elsewhere = sends.Attempts().Where(x => x.Sequence > mark && !StubbedSendExtensions.SameDestination(x.Destination, destination))
                .Select(x => x.Destination.ToString()).Distinct().ToList();

            Verdicts.Fail($"Expected sending to {destination} to be attempted {times(count)}, but it was attempted " +
                          $"{times(attempts.Count)}{(attempts.Count == 0 ? "" : ": " + describeAttempts(attempts))}." +
                          (elsewhere.Count > 0 ? $" Sends were attempted to {string.Join(", ", elsewhere)}." : "") +
                          " See the Send attempts report.");
        });
    }

    /// <inheritdoc cref="ThenSendAttempts(Uri, int)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("sending to {destination} is attempted {count} times")]
    public Task ThenSendAttempts(string destination, int count) => ThenSendAttempts(new Uri(destination), count);

    private async Task<IReadOnlyList<StubbedSendAttempt>> settledAttemptsAsync(Transports.Sending.StubbedSends sends,
        long mark, Uri destination, int count)
    {
        IReadOnlyList<StubbedSendAttempt> read() => sends.Attempts()
            .Where(x => x.Sequence > mark && StubbedSendExtensions.SameDestination(x.Destination, destination)).ToList();

        // GH-6821. Monotonic, not the application clock: a real-time polling budget and quiet spell, which a frozen
        // clock would never end
        var started = TimeProvider.System.GetTimestamp();
        var attempts = read();
        var changedAt = started;

        while (true)
        {
            var now = TimeProvider.System.GetTimestamp();
            if (attempts.Count > count || TimeProvider.System.GetElapsedTime(started, now) >= EventuallyTimeout) return attempts;

            // Settled: every envelope's last attempt was accepted, so nothing retries. Otherwise a quiet spell
            if (attempts.Count == count && (lastAttemptsAccepted(attempts) ||
                                            TimeProvider.System.GetElapsedTime(changedAt, now) >= SendAttemptsQuietPeriod))
            {
                return attempts;
            }

            await Task.Delay(50);

            var next = read();
            if (next.Count != attempts.Count) changedAt = TimeProvider.System.GetTimestamp();
            attempts = next;
        }
    }

    private static bool lastAttemptsAccepted(IReadOnlyList<StubbedSendAttempt> attempts)
        => attempts.GroupBy(x => x.EnvelopeId).All(x => x.Last().Outcome == StubbedSendOutcome.Accepted);

    private static string describeAttempts(IReadOnlyList<StubbedSendAttempt> attempts)
    {
        var first = attempts[0].AttemptedAt;
        return string.Join(", ", attempts.Select(x =>
            $"+{(x.AttemptedAt - first).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms " +
            (x.Outcome == StubbedSendOutcome.Failed && x.Exception is { } e ? $"failed ({e.GetType().Name})" : x.Outcome.ToString().ToLowerInvariant())));
    }

    private void reportSendAttempts(Transports.Sending.StubbedSends sends, long mark)
    {
        if (!SpecReport.IsRecording) return;

        var from = Math.Max(mark, root._reportedSendAttempt);
        var attempts = sends.Attempts().Where(x => x.Sequence > from).ToList();
        if (attempts.Count == 0) return;

        root._reportedSendAttempt = attempts[^1].Sequence;
        SpecReport.For<SendAttemptsReport>().Add(attempts);
    }

    // ---- the durable outbox -------------------------------------------------------------------------------------

    /// <summary>
    /// GH-6688. Nothing waits in the durable outbox of the application -- of the service named <paramref name="by" />
    /// when given -- in any of its message stores: the main one, an ancillary store's, a tenant database's. Read through
    /// each store's admin API, so it works for every durable store. Reads "the outbox is empty".
    /// </summary>
    /// <remarks>
    /// An envelope leaves the outbox once it is sent, or once a sending failure rule gives up on it, which can be well
    /// after the act. So the step looks again until the outbox is empty or <see cref="EventuallyTimeout" /> passes.
    /// The outbox exists only for an endpoint the application made durable (<c>UseDurableOutbox()</c>); an application
    /// with no message store at all fails the step, since it has no outbox to be empty.
    /// </remarks>
    /// <param name="by">The service whose outbox to read, one tracked with <see cref="AlsoTrack" />. This application when null.</param>
    [EventModelRole(SliceRole.Document, nameof(by))]
    [StepText("the outbox is empty")]
    public Task ThenOutboxIsEmpty(string? by = null)
    {
        var whose = by is null ? "the" : $"{by}'s";
        var text = $"{whose} outbox is empty";
        return inStep(ScenarioRecorder.Step("Then", text), async () =>
        {
            var runtime = by is null ? Services.GetRequiredService<IWolverineRuntime>() : wolverineRuntimeOf(by, text);
            if (!await outboxExistsAsync(runtime, $"Expected {whose} outbox to be empty")) return;

            var waiting = await eventuallyOutgoingAsync(runtime, null);
            Verdicts.Check("waiting", waiting.Count, 0);
            Verdicts.Fact(waiting.Count == 0,
                $"Expected {whose} outbox to be empty, but {describeWaiting(waiting)} still {(waiting.Count == 1 ? "waits" : "wait")} there.");
        });
    }

    /// <summary>
    /// GH-6688. Nothing waits in the durable outbox to be sent to <paramref name="destination" />, in any message store
    /// of the application -- of the service named <paramref name="by" /> when given. What a sending failure rule that
    /// gives up must leave behind: the envelope is neither sent nor retried forever. Reads "nothing waits in the outbox
    /// for kafka://topic/published-carts". Looks again, as <see cref="ThenOutboxIsEmpty" /> does.
    /// </summary>
    /// <param name="destination">The endpoint the envelopes are sent to.</param>
    /// <param name="by">The service whose outbox to read, one tracked with <see cref="AlsoTrack" />. This application when null.</param>
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(Uri destination, string? by = null)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var whose = by is null ? "the" : $"{by}'s";
        var text = $"nothing waits in {whose} outbox for {destination}";
        return inStep(ScenarioRecorder.Step("Then", text), async () =>
        {
            var runtime = by is null ? Services.GetRequiredService<IWolverineRuntime>() : wolverineRuntimeOf(by, text);
            if (!await outboxExistsAsync(runtime, $"Expected nothing in {whose} outbox for {destination}")) return;

            var waiting = await eventuallyOutgoingAsync(runtime, destination);
            Verdicts.Check("waiting", waiting.Count, 0);
            Verdicts.Fact(waiting.Count == 0,
                $"Expected nothing in {whose} outbox for {destination}, but {describeWaiting(waiting)} still " +
                $"{(waiting.Count == 1 ? "waits" : "wait")} there.");
        });
    }

    /// <inheritdoc cref="ThenNoOutgoingEnvelopesFor(Uri, string?)" />
    [EventModelRole(SliceRole.Document, nameof(destination))]
    [StepText("nothing waits in the outbox for {destination}")]
    public Task ThenNoOutgoingEnvelopesFor(string destination, string? by = null)
        => ThenNoOutgoingEnvelopesFor(new Uri(destination), by);

    private static async Task<IReadOnlyList<IMessageStore>> durableStoresOf(IWolverineRuntime runtime)
        => (await runtime.Stores.FindAllAsync()).Where(x => x is not NullMessageStore).ToList();

    private static async Task<bool> outboxExistsAsync(IWolverineRuntime runtime, string expectation)
    {
        if ((await durableStoresOf(runtime)).Count > 0) return true;

        return Verdicts.Fail($"{expectation}, but {runtime.Options.ServiceName} has no message store, so it keeps no " +
                             "durable outbox. Configure one (PersistMessagesWith..., or a store's IntegrateWithWolverine()) " +
                             "and make the sending endpoint durable with UseDurableOutbox().");
    }

    private async Task<IReadOnlyList<Envelope>> eventuallyOutgoingAsync(IWolverineRuntime runtime, Uri? destination)
    {
        async Task<IReadOnlyList<Envelope>> read()
        {
            var outgoing = new List<Envelope>();
            foreach (var store in await durableStoresOf(runtime))
            {
                outgoing.AddRange((await store.Admin.AllOutgoingAsync()).Where(x =>
                    destination is null || (x.Destination is { } d && StubbedSendExtensions.SameDestination(d, destination))));
            }

            return outgoing;
        }

        // GH-6821. Monotonic, not the application clock: a real-time polling budget, which a frozen clock would never end
        var started = TimeProvider.System.GetTimestamp();
        var waiting = await read();
        while (waiting.Count > 0 && TimeProvider.System.GetElapsedTime(started) < EventuallyTimeout)
        {
            await Task.Delay(100);
            waiting = await read();
        }

        return waiting;
    }

    private static string describeWaiting(IReadOnlyList<Envelope> waiting)
    {
        var described = waiting.Take(5).Select(x =>
            $"{x.MessageType ?? "an envelope"} {x.Id} to {x.Destination?.ToString() ?? "(no destination)"}" +
            (x.Attempts > 0 ? $" after {times(x.Attempts)}" : ""));
        return $"{waiting.Count} envelope{(waiting.Count == 1 ? "" : "s")} ({string.Join("; ", described)}" +
               $"{(waiting.Count > 5 ? "; ..." : "")})";
    }

    // ---- a raw message received through a listener's own mapper --------------------------------------------------

    /// <summary>
    /// GH-6688. The listener at <paramref name="listener" /> receives a raw message with this body -- JSON from a system
    /// that is not Wolverine, say -- and it goes the whole way a broker delivery goes: through the endpoint's own
    /// envelope mapper (<c>ReceiveRawJson&lt;T&gt;()</c>, <c>DefaultIncomingMessage&lt;T&gt;()</c>, an interop or custom
    /// mapper), the serializer and message type lookup of the handler pipeline, then the endpoint's handler pipeline and
    /// its error policies, and the scenario waits for everything it caused. So the step proves the contract and the
    /// handler end to end. Reads "the listener at kafka://topic/inventories receives a raw message".
    /// </summary>
    /// <remarks>
    /// <para>
    /// The listener need not run: in a host with stubbed external transports (<c>StubAllExternalTransports()</c>,
    /// <c>DisableAllExternalWolverineTransports()</c>) its endpoint is still configured, and that is what the step uses.
    /// It does not go through the durable inbox. Transports that can read a raw payload this way: Kafka, RabbitMQ,
    /// Azure Service Bus, Amazon SQS and NATS. Any other endpoint, or a <see cref="Uri" /> no endpoint has, fails the
    /// specification.
    /// </para>
    /// <para>
    /// A payload the listener cannot read -- JSON that does not fit the message type, no message type to read it as --
    /// is the act failing, as a handler throwing is: <see cref="Bobcat.CritterStack.CritterStackScenario.ThenRefusedWith{TException}" />
    /// judges it, and every other step fails saying so.
    /// </para>
    /// </remarks>
    /// <param name="listener">The listening endpoint, as its <see cref="Uri" />: <c>kafka://topic/inventories</c>.</param>
    /// <param name="payload">The message body as the other system sends it, encoded as UTF-8.</param>
    /// <param name="headers">The broker headers or attributes the message arrives with, if any.</param>
    /// <param name="configureTracking">Adjusts the tracked session.</param>
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return root.receiveRawAsync(listener, Encoding.UTF8.GetBytes(payload), payload, headers, configureTracking);
    }

    /// <inheritdoc cref="WhenReceivedRaw(Uri, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(string listener, string payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
        => WhenReceivedRaw(new Uri(listener), payload, headers, configureTracking);

    /// <inheritdoc cref="WhenReceivedRaw(Uri, string, IReadOnlyDictionary{string, string?}?, Func{TrackedSessionConfiguration, TrackedSessionConfiguration}?)" />
    [EventModelRole(SliceRole.Document, nameof(listener))]
    [StepText("the listener at {listener} receives a raw message")]
    public Task WhenReceivedRaw(Uri listener, byte[] payload, IReadOnlyDictionary<string, string?>? headers = null,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return root.receiveRawAsync(listener, payload, null, headers, configureTracking);
    }

    private async Task receiveRawAsync(Uri uri, byte[] payload, string? text, IReadOnlyDictionary<string, string?>? headers,
        Func<TrackedSessionConfiguration, TrackedSessionConfiguration>? configureTracking)
    {
        ArgumentNullException.ThrowIfNull(uri);

        var stepText = $"the listener at {uri} receives a raw message";
        var runtime = Services.GetRequiredService<IWolverineRuntime>() as WolverineRuntime
                      ?? throw new SpecCriticalException($"'{stepText}': the application has no Wolverine runtime.");
        var endpoint = rawListenerOf(runtime, uri, stepText);

        // Read before the act, as the listener reads it, so the message the handler gets is the act's own. A payload the
        // listener cannot read is the act failing, not the specification
        Envelope? envelope = null;
        object? message = null;
        Exception? unreadable = null;
        try
        {
            envelope = endpoint.MapRawMessage(payload, headers);
            message = await endpoint.ReadMessageFromAsync(envelope);
        }
        catch (Exception e)
        {
            unreadable = e;
        }

        if (unreadable is not null || envelope is null || message is null)
        {
            var failure = unreadable ?? new InvalidOperationException($"The listener at {uri} read no message from the payload");
            _dispatched = null;
            await ActAsync(stepText, _ =>
            {
                recordPayload(text, payload);
                return Task.FromException<ITrackedSession>(failure);
            });
            return;
        }

        envelope.Message = message;
        _dispatched = message;

        await ActAsync(stepText, tracking =>
        {
            recordPayload(text, payload);
            return ownCorrelation(configureTracking, tracking, null).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            {
                // Received now, under the act's correlation id, at the listener's address
                envelope.CorrelationId = ActCorrelationId;
                envelope.SentAt = runtime.DurabilitySettings.Clock.GetUtcNow();
                envelope.Destination ??= endpoint.Uri;

                var pipeline = new HandlerPipeline(runtime, runtime, endpoint) { TelemetryEnabled = endpoint.TelemetryEnabled };
                return pipeline.InvokeAsync(envelope, new RawDeliveryChannel(pipeline));
            }));
        });
    }

    private static void recordPayload(string? text, byte[] payload)
        => Verdicts.Value("payload", text ?? $"{payload.Length} bytes");

    private static Endpoint rawListenerOf(IWolverineRuntime runtime, Uri uri, string stepText)
    {
        var endpoint = runtime.Endpoints.EndpointFor(uri)
                       ?? runtime.Options.Transports.AllEndpoints().FirstOrDefault(x => StubbedSendExtensions.SameDestination(x.Uri, uri))
                       ?? throw new SpecCriticalException($"'{stepText}': the application has no endpoint at {uri}.");

        if (!endpoint.IsListener)
        {
            throw new SpecCriticalException($"'{stepText}': the endpoint at {uri} does not listen. Configure it with " +
                                            "ListenTo...(...) for the raw messages it receives.");
        }

        if (!endpoint.SupportsRawMessageReading)
        {
            throw new SpecCriticalException($"'{stepText}': the {endpoint.GetType().Name} endpoint at {uri} cannot take a raw " +
                                            "payload through its listener's mapper. Kafka, RabbitMQ, Azure Service Bus, Amazon " +
                                            "SQS and NATS endpoints can.");
        }

        // Compiled at startup with every listener, stubbed or not; compiled here for one added later
        endpoint.Compile(runtime);
        return endpoint;
    }

    // What a broker does with a delivery the pipeline settles: a completion is the end of it, and a requeue delivers
    // it again, as the stub transport does
    private sealed class RawDeliveryChannel(IHandlerPipeline pipeline) : IChannelCallback
    {
        public IHandlerPipeline? Pipeline => pipeline;

        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;

        public ValueTask DeferAsync(Envelope envelope) => new(pipeline.InvokeAsync(envelope, this));
    }
}

/// <summary>
/// GH-6688. Every attempt to send to a stubbed external endpoint that <c>ThenSendAttempts</c> saw since the act began,
/// to every destination, in order: what was sent where, when, and whether the send was accepted, failed or hung. The
/// timeline of a sending failure rule's retries. Written out when the scenario fails.
/// </summary>
public sealed class SendAttemptsReport : TableReport
{
    public override string Title => "Send attempts";

    /// <summary>Add these attempts, timed from the first.</summary>
    public void Add(IReadOnlyList<StubbedSendAttempt> attempts)
    {
        if (attempts.Count == 0) return;

        var first = attempts[0].AttemptedAt;
        foreach (var attempt in attempts)
        {
            var failed = attempt.Outcome == StubbedSendOutcome.Failed;
            Row(new List<CellResult>
            {
                new("at (ms)", ResultStatus.ok, (attempt.AttemptedAt - first).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)),
                new("destination", ResultStatus.ok, attempt.Destination.ToString()),
                new("message", ResultStatus.ok, attempt.MessageType?.Name ?? attempt.MessageTypeName ?? ""),
                new("message id", ResultStatus.ok, attempt.EnvelopeId == Guid.Empty ? "" : attempt.EnvelopeId.ToString()),
                failed
                    ? new CellResult("outcome", ResultStatus.failed)
                    {
                        Expected = "",
                        Actual = attempt.Outcome.ToString(),
                        Note = attempt.Exception is { } e ? $"{e.GetType().Name}: {e.Message}" : null
                    }
                    : new CellResult("outcome", ResultStatus.ok, attempt.Outcome.ToString())
            });
        }
    }
}
