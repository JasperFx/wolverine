using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports.Local;
using Wolverine.Util;

namespace Wolverine.Transports;

public interface IListenerCircuit
{
    ListeningStatus Status { get; }
    Endpoint Endpoint { get; }
    int QueueCount { get; }
    ValueTask PauseAsync(TimeSpan pauseTime);
    
    /// <summary>
    /// Pause the listener and fully drain any buffered messages before returning.
    /// Unlike PauseAsync (which may skip the drain to avoid deadlocks when called from
    /// within the handler pipeline), this method guarantees all queued messages are
    /// processed before returning. Safe to call from background threads.
    /// </summary>
    ValueTask PauseWithDrainAsync(TimeSpan pauseTime);
    
    ValueTask StartAsync();

    /// <summary>
    /// Force the listener to stop and rebuild its underlying transport listener even if it currently reports
    /// <see cref="ListeningStatus.Accepting"/>. This is the remediation primitive for recovering a "stuck"
    /// listener — e.g. a dead transport channel that the framework could not self-heal but that still reports
    /// Accepting — without bouncing the process. When <paramref name="force"/> is <c>false</c> this behaves like
    /// <see cref="StartAsync"/> (a no-op when already Accepting). The default implementation is the gentle
    /// <see cref="StartAsync"/>; circuits backed by a real transport listener override it to tear down and rebuild.
    /// </summary>
    ValueTask RestartAsync(bool force = true) => StartAsync();

    Task EnqueueDirectlyAsync(IEnumerable<Envelope> envelopes);
}

public interface IListeningAgent : IListenerCircuit
{
    Uri Uri { get; }

    /// <summary>
    /// Approximate timestamp of the last time queue activity was observed on this listener. Usually QueueCount
    /// change detection rather than individual message receipt -- but GH-4186 made the receivers that run
    /// without a BackPressureAgent (Inline, NativeAck) stamp their own receipts, because for those the change
    /// detection has no writer at all and the value would otherwise never move off construction time.
    /// </summary>
    DateTimeOffset LastQueueActivityAt { get; }

    ValueTask StopAndDrainAsync();

    ValueTask MarkAsTooBusyAndStopReceivingAsync();

    ValueTask LatchPermanently();

    /// <summary>
    /// GH-4199. Per-lane depth when this listener's receiver is group-partitioned, otherwise null. The
    /// aggregate <see cref="IListenerCircuit.QueueCount"/> cannot distinguish an evenly loaded partitioned
    /// listener from one where a single dominant group id has everything serialized behind it.
    /// </summary>
    PartitionedLaneDepth? LaneDepth => null;

    /// <summary>
    /// CritterWatch#942 — true when this listener's receiver execution block has faulted terminally
    /// (jasperfx#506). A faulted receiver can never make progress: its QueueCount freezes and every
    /// post from the receive loop throws, so the listener looks alive while dropping everything it
    /// receives. BackPressureAgent forces a full rebuild when it sees this; health checks should
    /// treat it as unhealthy. Default false for implementations that don't track it.
    /// </summary>
    bool ReceiverHasFaulted => false;

    /// <summary>
    /// GH-6331. Whether this listener holds the database lock that fences an exclusive database queue. Only
    /// <see cref="ListenerFenceStatus.NotFenced"/> and <see cref="ListenerFenceStatus.Held"/> allow the work only
    /// the owner of an exclusive listener may do.
    /// </summary>
    ListenerFenceStatus FenceStatus => ListenerFenceStatus.NotFenced;
}

public class ListeningAgent : IAsyncDisposable, IListeningAgent, IPausesForErrorPolicy
{
    private readonly BackPressureAgent? _backPressureAgent;
    private readonly CircuitBreaker? _circuitBreaker;

    /// <summary>Null unless the endpoint opted into a circuit breaker. Test seam.</summary>
    internal CircuitBreaker? CircuitBreaker => _circuitBreaker;

    // GH-5945. An error policy pause waiting to be reported as resumed
    private readonly ErrorPolicyPause _errorPolicyPause;

    /// <summary>Test seam.</summary>
    internal ErrorPolicyPause ErrorPolicyPause => _errorPolicyPause;
    private readonly ILogger _logger;
    private readonly HandlerPipeline _pipeline;
    private readonly WolverineRuntime _runtime;
    private IReceiver? _receiver;
    private IDisposable? _restarter;
    private ListenerInboxRecoveryLoop? _inboxRecovery;

    // GH-4776. The companion local queue's recovery, owned by this listener because the slot's ownership is what
    // decides who may execute from that queue. Starts and dies with the slot, exactly like _inboxRecovery does.
    private ListenerInboxRecoveryLoop? _companionInboxRecovery;
    private int _lastObservedQueueCount;
    // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
    private DateTimeOffset _lastQueueCountChangeAt = DateTimeOffset.UtcNow;
    private bool _disposed;

    public ListeningAgent(Endpoint endpoint, WolverineRuntime runtime)
    {
        Endpoint = endpoint;
        _runtime = runtime;
        Uri = endpoint.Uri;
        _logger = runtime.LoggerFactory.CreateLogger<ListeningAgent>();
        _errorPolicyPause = new ErrorPolicyPause(runtime, endpoint, _logger);

        if (endpoint.CircuitBreakerOptions != null)
        {
            _circuitBreaker = new CircuitBreaker(endpoint.CircuitBreakerOptions, this, runtime.Observer,
                runtime.DurabilitySettings.Clock);
            _pipeline = new HandlerPipeline(runtime,
                new CircuitBreakerTrackedExecutorFactory(_circuitBreaker, runtime), endpoint)
            {
                TelemetryEnabled = endpoint.TelemetryEnabled
            };
        }
        else
        {
            _pipeline = new HandlerPipeline(runtime, runtime, endpoint)
            {
                TelemetryEnabled = endpoint.TelemetryEnabled
            };
        }

        if (endpoint.ShouldEnforceBackPressure())
        {
            _backPressureAgent = new BackPressureAgent(this, endpoint, runtime.Observer, _logger,
                runtime.BackPressureSweeper);
            _backPressureAgent.Start();
        }
    }

    public IListener? Listener { get; private set; }

    /// <summary>Null unless the endpoint enforces back pressure. Test seam.</summary>
    internal BackPressureAgent? BackPressure => _backPressureAgent;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        _restarter?.SafeDispose();
        _backPressureAgent?.SafeDispose();
        stopInboxRecovery();

        // GH-6932. Nothing restarts a disposed listener. Rows still waiting to be released stay owned by this node
        // until they are stale, or until this node starts again and recovers its own rows
        Volatile.Write(ref _pausedForStoreOutage, 0);
        lock (_storeRecoveryGate)
        {
            _storeRecovery?.SafeDispose();
            _storeRecovery = null;
        }

        if (Listener != null)
        {
            await Listener.DisposeAsync();
        }

        _receiver?.Dispose();

        if (_circuitBreaker != null)
        {
            await _circuitBreaker.DisposeAsync();
        }

        _semaphore.Dispose();

        Listener = null;
        _receiver = null;
    }

    // CritterWatch#942 — the receive block's own depth PLUS the members this listener has fed into
    // message-batching pipelines that haven't reached a batch terminal yet. Without the second term,
    // BatchMessagesOf drains the (bounded, watched) receive block into an unbounded local execution
    // queue and back-pressure never fires while memory grows without bound.
    /// <summary>
    /// CritterWatch#942 — see <see cref="IListeningAgent.ReceiverHasFaulted"/>. True when the
    /// current receiver's execution block has faulted terminally (jasperfx#506).
    /// </summary>
    // GH-4191: Unwrap() first. Neither pass-through wrapper implements IFaultTrackingReceiver, so reading the raw
    // field made a terminally faulted receiver behind one report healthy forever -- and this flag is the only
    // thing BackPressureAgent has to notice it by. ReceiverWithRules is installed for any incoming envelope rule,
    // which includes a bare endpoint-level MessageType or TenantId, so "behind a wrapper" is the common case.
    public bool ReceiverHasFaulted => _receiver?.Unwrap() is IFaultTrackingReceiver { HasFaulted: true };

    /// <summary>
    /// GH-6331. See <see cref="IListeningAgent.FenceStatus"/>.
    /// </summary>
    public ListenerFenceStatus FenceStatus => Listener is IFencedListener fenced ? fenced.FenceStatus : ListenerFenceStatus.NotFenced;

    // GH-4186: IHasQueueDepth, not ILocalQueue. InlineReceiver and NativeAckReceiver both maintain a depth over
    // the same kind of block a BufferedReceiver does, but neither is a local queue -- deliberately, because a
    // delivery in those modes settles against the listener that brought it. Reading through ILocalQueue meant
    // both contributed a constant 0, so a saturated NativeAck listener was indistinguishable from an idle one.
    public int QueueCount => (_receiver is IHasQueueDepth q ? q.QueueCount : 0)
                             + _runtime.BatchingPendingCounts.PendingFor(Endpoint.Uri);

    /// <summary>
    /// GH-4199. Per-lane depth when this listener's receiver is group-partitioned, otherwise null. Read off
    /// the OUTER receiver deliberately: both wrappers delegate it, and the outer one is what
    /// <see cref="QueueCount"/> reads too, so the sum and its breakdown can never come from different layers.
    /// </summary>
    public PartitionedLaneDepth? LaneDepth => (_receiver as IHasQueueDepth)?.LaneDepth;

    /// <summary>
    /// Approximate timestamp of the last time a message was received on this listener. Receivers that stamp
    /// their own receipts (<c>InlineReceiver</c>, <c>NativeAckReceiver</c>) report it directly; everything else
    /// falls back to observing QueueCount changes, which is driven by BackPressureAgent polling or explicit
    /// calls to <see cref="UpdateQueueCountObservation"/>.
    /// </summary>
    public DateTimeOffset LastQueueActivityAt
    {
        get
        {
            // GH-4186. The change-detection heuristic has exactly one writer, and that writer is
            // BackPressureAgent -- which does not run for Inline endpoints, nor for most NativeAck ones. For those
            // the fallback below would return the construction timestamp forever, so prefer whatever the
            // receiver stamped on receipt when it is the more recent of the two.
            if (_receiver is IHasQueueDepth { LastReceivedAt: { } received } && received > _lastQueueCountChangeAt)
            {
                return received;
            }

            return _lastQueueCountChangeAt;
        }
    }

    /// <summary>
    /// Call periodically to update the heuristic for last message received.
    /// If QueueCount has changed since the last observation, the timestamp is updated.
    /// </summary>
    internal void UpdateQueueCountObservation()
    {
        var current = QueueCount;
        if (current != _lastObservedQueueCount)
        {
            // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
            _lastQueueCountChangeAt = DateTimeOffset.UtcNow;
            _lastObservedQueueCount = current;
        }
    }

    public async Task EnqueueDirectlyAsync(IEnumerable<Envelope> envelopes)
    {
        // GH-4188. Branch on the receiver that actually executes messages, not on whatever wrapper happens to be
        // in front of it. Endpoint.MaybeWrapReceiver wraps in ReceiverWithRules for any incoming envelope rule --
        // and ReceiverWithRules is unconditionally an ILocalQueue, so a wrapped NativeAck or Inline receiver used
        // to match the ILocalQueue branch below and throw from inside ReceiverWithRules.EnqueueAsync, exactly
        // re-creating the GH-4011 failure. A GlobalPartitionedInterceptor is not an ILocalQueue at all, so
        // anything behind it fell all the way through to the throw.
        //
        // Dispatch still goes through the OUTER receiver everywhere it can, so the wrappers keep doing their jobs
        // (applying the incoming rules, re-routing globally partitioned messages). Only the ILocalQueue branch
        // enqueues into the unwrapped receiver -- which is what ReceiverWithRules.EnqueueAsync delegates to anyway.
        // Null until StartAsync has built one; that falls through to the same throw it always did.
        var actual = _receiver?.Unwrap();

        if (actual is BufferedReceiver)
        {
            // GH-5676. The callback marks each inbox row Handled when the envelope's handler completes. The buffered
            // receiver recognizes it as an IRecoveredEnvelopeListener and does not complete these envelopes on arrival
            // the way it completes a broker delivery
            // Agent is latched if listener is null
            await _receiver!.ReceivedAsync(new RetryOnInlineChannelCallback(Listener!, _runtime), envelopes.ToArray());
        }
        else if (actual is ILocalQueue queue)
        {
            var uniqueNodeId = _runtime.DurabilitySettings.AssignedNodeNumber;
            foreach (var envelope in envelopes)
            {
                envelope.OwnerId = uniqueNodeId;
                await queue.EnqueueAsync(envelope);
            }
        }
        else if (actual is InlineReceiver)
        {
            // Agent is latched if listener is null
            await _receiver!.ReceivedAsync(new RetryOnInlineChannelCallback(Listener!, _runtime), envelopes.ToArray());
        }
        else if (actual is NativeAckReceiver)
        {
            // GH-4011. Same shape as the InlineReceiver case above, and for the same reason: a receiver whose
            // settlement rides the listener rather than a local queue. These envelopes come from the message
            // store (DLQ replay per GH-1942, scheduled-message firing), not from a broker delivery, so there is
            // no delivery tag to ack -- RetryOnInlineChannelCallback marks the inbox row handled and only then
            // forwards to the real listener. Without this branch a NativeAck endpoint in an application that
            // also has persistence configured -- durable outbox for sending, native acks on one flooding
            // listener, a perfectly legitimate combination -- threw on any DLQ replay targeting it.
            // Agent is latched if listener is null
            await _receiver!.ReceivedAsync(new RetryOnInlineChannelCallback(Listener!, _runtime), envelopes.ToArray());
        }
        else if (actual is GlobalPartitionedReceiverBridge)
        {
            // Forward to the companion local queue for sequential processing
            foreach (var envelope in envelopes)
            {
                // GH-4288. Everything routed through here (inbox recovery, DLQ replay, scheduled
                // firing) came out of the message store, so the inbox row already exists. Without
                // this the companion local queue's DurableReceiver re-stored each envelope and the
                // resulting DuplicateIncomingEnvelopeException kept recovered messages stuck forever.
                envelope.WasPersistedInInbox = true;
                await _receiver!.ReceivedAsync(Listener!, envelope);
            }
        }
        else
        {
            throw new InvalidOperationException("There is no active, local queue for this listening endpoint at " +
                                                Endpoint.Uri);
        }
    }

    public Endpoint Endpoint { get; }

    public Uri Uri { get; }

    public ListeningStatus Status { get; private set; } = ListeningStatus.Stopped;

    /// <summary>
    /// Immediately latch the receiver to stop processing new messages from its internal queue.
    /// Does not stop the listener or drain — just prevents the receiver from executing any more messages.
    /// </summary>
    public void LatchReceiver()
    {
        // GH-3709. Deliberately a single ILatchedReceiver test rather than an if/else chain naming each
        // receiver type. As a chain this silently missed NativeAckReceiver when GH-3708 added it, and an
        // unlatched receiver's DrainAsync returns immediately instead of waiting for in-flight handlers --
        // so a stop-and-drain closed the transport channel underneath running work, the unsettled deliveries
        // were requeued, and on an exclusive listener handoff the new owner re-ran them concurrently with
        // the old owner. That is exactly the intra-group concurrency the partitioned modes forbid.
        // GH-4188: Unwrap() rather than a single ReceiverWithRules cast -- the wrappers nest, and a receiver
        // behind a GlobalPartitionedInterceptor was silently never latched at all.
        var actual = _receiver?.Unwrap();
        if (actual is ILatchedReceiver latched)
        {
            latched.Latch();
        }
    }

    public async ValueTask StopAndDrainAsync()
    {
        await StopAndDrainCoreAsync(latchBeforeDrain: true, drainCompanionQueue: true);
    }

    /// <summary>
    /// Shared implementation for stop-and-drain. When <paramref name="latchBeforeDrain"/> is
    /// <c>true</c> (normal shutdown), the receiver is latched before <see cref="IReceiver.DrainAsync"/>
    /// so that the drain knows it is safe to wait for any in-flight messages to complete.
    /// When <c>false</c> (pause triggered from within the handler pipeline, e.g. rate limiting),
    /// the receiver is <em>not</em> pre-latched, so <see cref="IReceiver.DrainAsync"/> sees
    /// <c>_latched == false</c> and returns immediately — avoiding a deadlock caused by the
    /// current message's execute frame being on the call stack. A durable receiver still holds its
    /// inbox rows until the handlers running at that moment finish (F15), on a continuation rather than
    /// on this frame.
    /// </summary>
    /// <param name="drainCompanionQueue">
    /// GH-4777. True only when this is a real stop -- an exclusive-listener agent handing its slot to
    /// another node, <see cref="LatchPermanently"/>, or process shutdown. A rate-limit or circuit-breaker
    /// pause passes false: this node still owns the slot, nothing else will touch those group ids while it
    /// is paused, so there is no concurrency to prevent and no reason to dump the companion queue's backlog
    /// back into the inbox.
    /// </param>
    /// <param name="detachFromCaller">
    /// GH-5964. True only for a pause raised from inside the handler pipeline by an error policy or a rate limit. The
    /// listener is taken out of service before this returns, but stopping and disposing it finishes on a detached task:
    /// see <see cref="stopDetached" />.
    /// </param>
    private async ValueTask StopAndDrainCoreAsync(bool latchBeforeDrain, bool drainCompanionQueue = false,
        bool detachFromCaller = false)
    {
        // GH-4866. A back pressure resume must never run beside a stop. The stop drops _receiver before it drains,
        // so for the length of the drain a too-busy listener reads TooBusy with a local count of 0, which is exactly
        // what the sweep restarts on; and the stop does not hold _semaphore (PauseForInboxRecoveryAsync calls it
        // with the semaphore held). Counted here, ResumeFromBackPressureAsync declines while any stop is under way,
        // and a resume that was already starting the listener is waited out first, so the stop then finds the
        // listener it built and stops that too.
        Task? resuming;
        Task[] pausing = [];
        lock (_backPressureGate)
        {
            _stopsInProgress++;
            resuming = _backPressureResume;

            // GH-7102. A real stop gives this listener up. From here on no pause may mark it paused, and nothing a pause
            // left behind to restart it may do so, until it is started again explicitly
            if (drainCompanionQueue)
            {
                _givenUp = true;
                pausing = _pausing.ToArray();
            }
        }

        try
        {
            if (resuming != null)
            {
#pragma warning disable VSTHRD003 // started by the resume, and waiting it out is the whole point
                await resuming;
#pragma warning restore VSTHRD003
            }

            if (pausing.Length > 0) await waitForPausesAsync(pausing);

            if (!drainCompanionQueue) _companionLeftRunning = true;

            await stopAndDrainAsync(latchBeforeDrain, drainCompanionQueue, detachFromCaller);
        }
        finally
        {
            lock (_backPressureGate)
            {
                _stopsInProgress--;
            }
        }
    }

    private async ValueTask stopAndDrainAsync(bool latchBeforeDrain, bool drainCompanionQueue, bool detachFromCaller)
    {
        // GH-7129. Read together with the count: a start under way either sees the count and undoes itself, or was over
        // before, and then there is a listener to stop here
        bool notRunning;
        lock (_backPressureGate)
        {
            notRunning = Status is ListeningStatus.Stopped or ListeningStatus.GloballyLatched or ListeningStatus.Paused;
            if (drainCompanionQueue && Status != ListeningStatus.Accepting) _stopsBeforeAccepting++;
        }

        // GH-3590. Always tear the loop down first -- StartAsync() rebuilds it when this listener becomes
        // the active one again.
        stopInboxRecovery();

        // GH-5964. A real stop (shutdown, a slot handoff, LatchPermanently) also sees the end of a listener an error
        // policy pause let go of, even though the paused agent itself has nothing left to stop
        if (latchBeforeDrain)
        {
            await waitForDetachedStopAsync();

            // GH-6932. A real stop ends a store outage pause: the store's recovery must not start this listener again.
            // The probe itself keeps going for any rows still waiting to be released
            Volatile.Write(ref _pausedForStoreOutage, 0);
        }

        if (drainCompanionQueue)
        {
            _restarter?.SafeDispose();
            _restarter = null;

            // GH-7102. The pause has already stopped the listener, but it left the slot's companion queue working because
            // this node still owned the slot. It does not any more, so the queue has to be drained like in any other
            // stop, or this node runs its backlog beside the slot's next owner (GH-4777). Stopped is a pause this stop
            // overtook while it was still taking the listener out of service
            // GH-7156. GloballyLatched is the end of such a pause that found a restriction on the listener
            if (Status == ListeningStatus.Paused ||
                (Status is ListeningStatus.Stopped or ListeningStatus.GloballyLatched && _companionLeftRunning))
            {
                _companionLeftRunning = false;
                await drainCompanionQueueAsync();

                // A listener the restriction holds stays held
                if (Status != ListeningStatus.GloballyLatched) Status = ListeningStatus.Stopped;
                _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));
                _logger.LogInformation("Stopped the paused message listener at {Uri}", Uri);
                return;
            }
        }

        if (Status is ListeningStatus.Stopped or ListeningStatus.GloballyLatched or ListeningStatus.Paused)
        {
            return;
        }

        // GH-7129. The start under way undoes itself. It does not for a pause, which has to stop whatever came up meanwhile
        if (notRunning && drainCompanionQueue) return;

        var listener = Listener;
        var receiver = _receiver;

        // GH-7118. Before the listener stops, for every kind of stop: some listeners wait for the messages they handed out
        await _pipeline.StopWaitingForBatchesAsync();

        // GH-5926. A listener back pressure paused in place is still Listener, so a real stop stops and disposes it
        // like any other. Only a listener back pressure stopped outright is missing, as GH-4866 below describes
        _pausedInPlace = null;

        // GH-4866. A listener paused by back pressure has no IListener -- MarkAsTooBusyAndStopReceivingAsync
        // stopped and disposed it -- but it still has the receiver, deliberately, because the backlog that
        // receiver holds is what has to drain before the listener may resume. This used to return right here
        // on `listener == null`, which made a stop in the TooBusy state a no-op: no latch, no receiver drain,
        // no companion-queue drain (GH-4777), and Status left at TooBusy. The exclusive-listener agent still
        // reported a clean stop, so the leader started the slot on another node while this one kept
        // executing its backlog beside it; and with Status still TooBusy, the next back pressure sweep that
        // found the queue under BufferingLimits.Restart called StartAsync() and put this node back on a slot
        // it no longer owned. A missing listener means there is nothing to stop, not nothing to do.
        if (listener == null && receiver == null)
        {
            Status = ListeningStatus.Stopped;
            _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));
            return;
        }

        if (detachFromCaller)
        {
            stopDetached(listener, receiver);
            return;
        }

        var listenerDisposed = false;
        try
        {
            using var activity = WolverineTracing.ActivitySource.StartActivity(WolverineTracing.StoppingListener);
            activity?.SetTag(WolverineTracing.EndpointAddress, Uri);

            // GH-5257. A real stop interrupts any inline retry cooldown on this listener BEFORE the listener
            // is stopped, because some listeners (the Azure Service Bus session listener) join the processing
            // of the messages they handed out, and a cooldown would hold that join to its end. A pause from
            // inside the pipeline (latchBeforeDrain: false) leaves them alone: the listener resumes later.
            if (latchBeforeDrain)
            {
                await _pipeline.SignalStoppingAsync();
            }

            if (listener != null)
            {
                await listener.StopAsync();
            }

            // When called during normal shutdown, latch BEFORE drain so DrainAsync knows
            // it can safely wait for in-flight messages to complete.
            // When called from within the handler pipeline (e.g. PauseListenerContinuation),
            // do NOT latch here: DrainAsync will see _latched==false and return immediately,
            // preventing a deadlock with the current message's execute frame.
            if (latchBeforeDrain)
            {
                LatchReceiver();
            }

            Listener = null;
            _receiver = null;

            if (receiver != null)
            {
                await receiver.DrainAsync();
            }

            // GH-4777. Has to come after the listener is stopped, so nothing new arrives from the broker
            // while the companion queue is finishing, and before Status flips to Stopped, so the agent's
            // StopAsync does not return until the backlog is settled. ReassignAgent will not start this
            // slot on the gaining node until that return is confirmed, which is what makes the handoff
            // free of overlap rather than merely shorter.
            if (drainCompanionQueue)
            {
                await drainCompanionQueueAsync();
            }

            if (listener != null)
            {
                listenerDisposed = true;
                try
                {
                    await listener.DisposeAsync();
                }
                catch (ObjectDisposedException)
                {
                    // Listener may already be disposed during rapid pause/stop cycles.
                }
            }

            receiver?.Dispose();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to stop and drain the listener for {Uri}", Uri);

            // GH-5934. Some listeners (Kafka) only stop fetching in StopAsync and let go of their broker connection in
            // DisposeAsync, after the drain. A failure part way through (an inline drain that timed out, say) must not
            // leave that connection open. Bounded, because a listener whose receive loop is still stuck in a handler
            // may wait on it while disposing, and that must not hold shutdown (GH-3434).
            if (listener != null && !listenerDisposed)
            {
                try
                {
                    await listener.DisposeAsync().AsTask().WaitAsync(_runtime.DurabilitySettings.DrainTimeout);
                }
                catch (Exception disposeFailure)
                {
                    _logger.LogError(disposeFailure, "Unable to dispose the listener for {Uri} after a failed stop", Uri);
                }
            }
        }

        Status = ListeningStatus.Stopped;
        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

        _logger.LogInformation("Stopped message listener at {Uri}", Uri);
    }

    // GH-7102. Under _backPressureGate. True from the start of a real stop until the next explicit start: another node
    // may own this listener's queue by now, so a pause's own restart must not bring it back here
    private bool _givenUp;

    // GH-7102. A pause stopped the listener and left the slot's companion queue working, and no start or stop has followed
    private volatile bool _companionLeftRunning;

    // GH-7102. Under _backPressureGate. The pauses that are taking this listener out of service right now
    private readonly List<Task> _pausing = [];

    /// <summary>
    /// GH-7102. Called before a pause touches the listener. False once a real stop has begun: there is nothing left to
    /// pause. A real stop that arrives while the pause is under way waits for it, so the two never take the same listener
    /// apart side by side.
    /// </summary>
    private bool tryBeginPause(out TaskCompletionSource pausing)
    {
        pausing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_backPressureGate)
        {
            if (_givenUp) return false;
            _pausing.Add(pausing.Task);
            return true;
        }
    }

    private void endPause(TaskCompletionSource pausing)
    {
        lock (_backPressureGate)
        {
            _pausing.Remove(pausing.Task);
        }

        pausing.TrySetResult();
    }

    /// <summary>
    /// GH-7102. The listener is out of service, so report it as paused and leave <paramref name="restarter" /> in charge
    /// of bringing it back. Unless a real stop arrived in the meantime: then the listener stays stopped.
    /// </summary>
    private bool tryMarkAsPaused(Func<IDisposable>? restarter)
    {
        lock (_backPressureGate)
        {
            if (_givenUp) return false;

            Status = ListeningStatus.Paused;

            // GH-5213. A circuit breaker can pause again before the previous pause is over -- failures still in flight
            // when the listener stopped are reported afterwards. Left running, every earlier Restarter fires too, the
            // restarts race in StartAsync, and all but the last set of listeners they build are never stopped: their
            // consumers stay on the broker. The latest pause owns the restart.
            _restarter?.SafeDispose();
            _restarter = restarter?.Invoke();
        }

        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, ListeningStatus.Paused));
        return true;
    }

    private async Task waitForPausesAsync(Task[] pausing)
    {
        try
        {
            // Bounded, because a pause raised from inside a handler can itself be waiting for that handler
            await Task.WhenAll(pausing).WaitAsync(_runtime.DurabilitySettings.DrainTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "A pause of the listener at {Uri} had not finished within the drain timeout of {DrainTimeout}; stopping the listener anyway",
                Uri, _runtime.DurabilitySettings.DrainTimeout);
        }
    }

    // GH-5964. The stop of the last listener an error policy pause let go of, until a start or a real stop sees it end
    private Task? _detachedStop;

    /// <summary>
    /// GH-5964. Stops the listener for a pause raised from inside the handler pipeline without making the caller
    /// wait for it. In an Inline endpoint that pipeline runs inside the transport's own delivery callback, and stopping
    /// or disposing the listener from there can wait on that very callback: Rabbit MQ's channel close waits for the
    /// consumer dispatcher to finish the delivery being handled (and holds up the connection's other channels while it
    /// does), and Azure Service Bus's <c>StopProcessingAsync</c> waits for every running message handler. The pause then
    /// never got past the stop -- no Paused status, no restart, a queue left with no consumer and a shutdown that hung.
    /// <para>
    /// The listener and receiver are dropped and the receiver latched before this returns, and the listener's stop
    /// is started here, so it stops receiving as early as it would have; only the waiting moves off the caller. The
    /// listener is disposed once the message that asked for the pause has finished and settled against it. The next
    /// start, and any real stop, wait for all of that first (bounded by the drain timeout).
    /// </para>
    /// </summary>
    private void stopDetached(IListener? listener, IReceiver? receiver)
    {
        Listener = null;
        _receiver = null;

        // Started, not awaited: runs here up to the listener's first real wait
        var stopping = listener == null ? Task.CompletedTask : stopDetachedListenerAsync(listener);

        // Not latched first, so this returns at once rather than waiting for the handler that asked for the pause
        var draining = receiver == null ? Task.CompletedTask : drainDetachedReceiverAsync(receiver);

        _detachedStop = finishDetachedStopAsync(stopping, draining, listener, receiver);

        Status = ListeningStatus.Stopped;
        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

        _logger.LogInformation("Stopped message listener at {Uri}", Uri);
    }

    private async Task stopDetachedListenerAsync(IListener listener)
    {
        try
        {
            await listener.StopAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to stop the listener for {Uri}", Uri);
        }
    }

    private async Task drainDetachedReceiverAsync(IReceiver receiver)
    {
        try
        {
            await receiver.DrainAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to drain the receiver for {Uri}", Uri);
        }
    }

    private async Task finishDetachedStopAsync(Task stopping, Task draining, IListener? listener, IReceiver? receiver)
    {
#pragma warning disable VSTHRD003 // both were started by stopDetached for exactly this method to finish
        await stopping;
        await draining;
#pragma warning restore VSTHRD003

        // The message whose error policy paused the listener is still running on the listener's delivery callback,
        // and settles against the listener once its error policy is done (the pause comes first). Disposing the
        // listener before then would close the transport channel under that settle.
        if (receiver?.Unwrap() is IRunsOnTheListenersCallback inline)
        {
            try
            {
                await inline.WaitForInFlightMessagesAsync(_runtime.DurabilitySettings.DrainTimeout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "Messages were still executing at {Uri} a drain timeout of {DrainTimeout} after an error policy paused the listener; disposing it anyway",
                    Uri, _runtime.DurabilitySettings.DrainTimeout);
            }
        }

        if (listener != null)
        {
            try
            {
                await listener.DisposeAsync();
            }
            catch (ObjectDisposedException)
            {
                // Listener may already be disposed during rapid pause/stop cycles.
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to dispose the listener for {Uri} after pausing it", Uri);
            }
        }

        try
        {
            receiver?.Dispose();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to dispose the receiver for {Uri} after pausing it", Uri);
        }
    }

    private async ValueTask waitForDetachedStopAsync()
    {
        var detached = _detachedStop;
        if (detached == null) return;

        try
        {
#pragma warning disable VSTHRD003 // started by stopDetached, and seeing it end is the point
            await detached.WaitAsync(_runtime.DurabilitySettings.DrainTimeout);
#pragma warning restore VSTHRD003
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "The listener for {Uri} that an error policy pause let go of had not finished stopping within the drain timeout of {DrainTimeout}",
                Uri, _runtime.DurabilitySettings.DrainTimeout);
        }

        if (detached.IsCompleted)
        {
            _ = Interlocked.CompareExchange(ref _detachedStop, null, detached);
        }
    }

    public async ValueTask LatchPermanently()
    {
        await StopAndDrainAsync();

        Status = ListeningStatus.GloballyLatched;
        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

        _logger.LogInformation("Listener at {Uri} has been permanently latched", Uri);
        await _runtime.Observer.ListenerLatched(Endpoint);
    }

    public async ValueTask RestartAsync(bool force = true)
    {
        if (force)
        {
            // Tear the listener down even when Status still reports Accepting — the underlying transport channel
            // may be dead while the orchestration status is stale (the #3171-class state, or anything the framework
            // can't self-heal). StopAndDrainAsync sets Status to Stopped, so the StartAsync() below is no longer a
            // no-op and fully rebuilds the listener.
            await StopAndDrainAsync();
        }

        await StartAsync();
    }

    public ValueTask StartAsync()
    {
        return startAsync(CircuitBreakerResetReason.ExplicitStart);
    }

    /// <param name="resumingFromPause">
    /// GH-7102. True when this start is the end of a pause rather than somebody asking for the listener. It does nothing
    /// once a real stop has given the listener up, and a real stop that arrives while it runs waits for it and then stops
    /// the listener it built. Without that, a slot that moved to another node during a pause came back to life here too.
    /// </param>
    private async ValueTask startAsync(CircuitBreakerResetReason reason, bool resumingFromPause = false)
    {
        if (Status == ListeningStatus.Accepting)
        {
            return;
        }

        // GH-5217. Serialized through the same semaphore as PauseForInboxRecoveryAsync and
        // MarkAsTooBusyAndStopReceivingAsync, with the same re-check once it is held. StartAsync is reached from the
        // circuit breaker Restarter, InboxHealthRestarter, back pressure, agent-restriction resume and the control
        // endpoint. Without the lock, two overlapping starts both got past the Accepting check above, both built a
        // full listener set, and the second replaced Listener -- leaving the first set's broker consumers attached
        // to the queue with nothing that would ever stop them. No caller holds _semaphore when it calls this, and
        // nothing under startListenerAsync() calls back into this agent's locked methods.
        await _semaphore.WaitAsync();
        TaskCompletionSource? resuming = null;
        try
        {
            if (Status == ListeningStatus.Accepting)
            {
                return;
            }

            lock (_backPressureGate)
            {
                if (resumingFromPause)
                {
                    if (_givenUp) return;

                    resuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _backPressureResume = resuming.Task;
                }
                else
                {
                    _givenUp = false;
                }
            }

            await startListenerAsync();
        }
        finally
        {
            if (resuming != null)
            {
                lock (_backPressureGate)
                {
                    _backPressureResume = null;
                }

                resuming.SetResult();
            }

            _semaphore.Release();
        }

        // GH-5446. Outside the semaphore, so an observer that reaches back into this listener cannot deadlock it.
        // Only a start that actually reached Accepting counts: one refused by an agent restriction leaves the
        // breaker's reset pending for whichever start does get there.
        if (Status == ListeningStatus.Accepting)
        {
            // GH-6932. Whoever started it, a listener the store outage paused is receiving again
            await endStoreOutagePauseAsync();

            if (_circuitBreaker != null)
            {
                await _circuitBreaker.ListenerResumedAsync(reason, _logger);
            }

            // GH-5945. Same rule for an error policy's pause
            await _errorPolicyPause.ResumedAsync();
        }
    }

    // GH-4866. Guards _stopsInProgress and _backPressureResume, so a stop and a back pressure resume each see the
    // other: see StopAndDrainCoreAsync and ResumeFromBackPressureAsync. GH-7102: the same for a stop and the resume that
    // ends a pause, and for a stop and a pause, through _givenUp and _pausing.
    private readonly object _backPressureGate = new();
    private int _stopsInProgress;
    private Task? _backPressureResume;

    /// <summary>
    /// GH-4866. The back pressure sweep's way back in. Unlike <see cref="StartAsync" /> it only restarts a listener
    /// that back pressure paused and that nothing has stopped since: the sweep decides from <see cref="Status" /> and
    /// <see cref="QueueCount" /> before it calls this, and a stop can land in between, or already be draining with the
    /// receiver dropped (a count of 0). Restarting then put the listener, and a global partition slot's companion
    /// queue, back to work on a slot this node had just given up. Answers whether it restarted the listener.
    /// </summary>
    internal async ValueTask<bool> ResumeFromBackPressureAsync()
    {
        TaskCompletionSource? resuming = null;

        // Same semaphore as StartAsync and MarkAsTooBusyAndStopReceivingAsync, so the TooBusy read below cannot
        // interleave with either of them
        await _semaphore.WaitAsync();
        try
        {
            lock (_backPressureGate)
            {
                if (Status != ListeningStatus.TooBusy || _stopsInProgress > 0)
                {
                    return false;
                }

                resuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _backPressureResume = resuming.Task;
            }

            await startListenerAsync();
        }
        finally
        {
            if (resuming != null)
            {
                lock (_backPressureGate)
                {
                    _backPressureResume = null;
                }

                resuming.SetResult();
            }

            _semaphore.Release();
        }

        // As in startAsync, outside the semaphore
        if (Status == ListeningStatus.Accepting)
        {
            if (_circuitBreaker != null)
            {
                await _circuitBreaker.ListenerResumedAsync(CircuitBreakerResetReason.ExplicitStart, _logger);
            }

            await _errorPolicyPause.ResumedAsync();
        }

        return true;
    }

    // GH-5926. The listener back pressure paused in place, still held as Listener, until it is resumed or stopped
    private IPausesForBackPressure? _pausedInPlace;

    internal bool IsPausedInPlace => _pausedInPlace != null;

    // Called with _semaphore held
    private async ValueTask<bool> tryPauseInPlaceAsync(IListener listener)
    {
        if (listener is not IPausesForBackPressure { PausesForBackPressure: true } pausable) return false;

        try
        {
            await pausable.PauseForBackPressureAsync();
            _pausedInPlace = pausable;
            return true;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to pause the listener for {Uri} in place, so it is being stopped instead", Uri);
            return false;
        }
    }

    // Called with _semaphore held. True if a listener paused in place by back pressure is receiving again
    private async ValueTask<bool> tryResumeInPlaceAsync()
    {
        var paused = _pausedInPlace;
        if (paused == null) return false;
        _pausedInPlace = null;

        // A restriction or a faulted receiver means the listener must not simply carry on: tear the paused one down
        // and let the start below decide, exactly as it would for a listener back pressure had stopped
        var restricted = _runtime.DurabilitySettings.Mode == DurabilityMode.Balanced
                         && _runtime.Restrictions.IsPaused(Uri);
        var faulted = _receiver?.Unwrap() is IFaultTrackingReceiver { HasFaulted: true };

        if (!restricted && !faulted && ReferenceEquals(Listener, paused))
        {
            try
            {
                await paused.ResumeAfterBackPressureAsync();

                // GH-7020. What was sent while this listener was too busy went through the slot's queue
                await beginGlobalPartitionCatchUpAsync();

                Status = ListeningStatus.Accepting;
                _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));
                _logger.LogInformation("Resumed message listening at {Uri}", Uri);
                return true;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to resume the paused listener for {Uri}, so it is being rebuilt", Uri);
            }
        }

        if (ReferenceEquals(Listener, paused))
        {
            Listener = null;
        }

        try
        {
            await paused.StopAsync();
            await paused.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Unable to cleanly stop the paused listener for {Uri}", Uri);
        }

        return false;
    }

    // GH-7129. Under _backPressureGate. The stops that found no listener to stop, because it was not running yet
    private int _stopsBeforeAccepting;

    /// <summary>
    /// GH-7129. Called with _semaphore held. Most listeners receive as soon as they are built, before their start is over,
    /// so a start that fails after that point has to stop what it built: nobody else knows about it, and the retry builds
    /// another one. The same goes for a start that ends after this listener was stopped, or disposed, or its host stopped.
    /// </summary>
    private async ValueTask startListenerAsync()
    {
        var before = Status;
        var kept = _receiver;
        int stops;
        lock (_backPressureGate)
        {
            stops = _stopsBeforeAccepting;
        }

        try
        {
            await buildAndStartListenerAsync();
        }
        catch (Exception)
        {
            bool overtaken;
            lock (_backPressureGate)
            {
                overtaken = isOvertaken(stops);

                // Without a stop meanwhile, whoever paused this listener finds it paused as before
                if (Status == ListeningStatus.Accepting) Status = overtaken ? ListeningStatus.Stopped : before;
            }

            // A slot whose listener is only paused is still this node's, and its companion queue goes on working. Not after
            // a real stop: that one drained the queue, and this start may have started it again
            await undoStartAsync(overtaken ? null : kept,
                givesUpSlot: overtaken || before is not (ListeningStatus.Paused or ListeningStatus.TooBusy));
            throw;
        }

        if (Status != ListeningStatus.Accepting) return;

        lock (_backPressureGate)
        {
            if (!isOvertaken(stops)) return;

            Status = ListeningStatus.Stopped;
        }

        _logger.LogInformation("Listener at {Uri} was stopped while it was starting, so it does not start", Uri);
        await undoStartAsync(null, givesUpSlot: true);
        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));
    }

    // Called with _backPressureGate held
    private bool isOvertaken(int stopsBefore) =>
        stopsBefore != _stopsBeforeAccepting || _disposed || _runtime.Stopping.IsCancellationRequested;

    /// <summary>
    /// GH-7129. Stop what a start built, in the order of a normal stop, so whatever the listener has taken meanwhile is
    /// finished or handed back. Deliberately not StopAndDrainAsync(): that one can wait for the very resume this runs in.
    /// </summary>
    /// <param name="kept">The receiver from before the start, with a backlog of its own. It stays for the next start</param>
    /// <param name="givesUpSlot">Whether a global partition slot's companion queue is drained too</param>
    private async Task undoStartAsync(IReceiver? kept, bool givesUpSlot)
    {
        // GH-7118. Before the listener stops, as in stopAndDrainAsync(): it may wait for the messages it handed out
        await tryUndoAsync(async () => await _pipeline.StopWaitingForBatchesAsync());

        stopInboxRecovery();

        var listener = Listener;
        var receiver = ReferenceEquals(_receiver, kept) ? null : _receiver;
        Listener = null;
        _pausedInPlace = null;

        // GH-5257. Before the listener stops, as in a real stop: some listeners wait for the messages they handed out, and a
        // retry cooldown would hold that up. A receiver that stays has its own messages, which go on
        if (receiver != null) await tryUndoAsync(async () => await _pipeline.SignalStoppingAsync());

        if (listener != null) await tryUndoAsync(() => listener.StopAsync());

        if (receiver != null)
        {
            LatchReceiver();
            _receiver = null;
            await tryUndoAsync(() => receiver.DrainAsync());
        }

        if (givesUpSlot) await drainCompanionQueueAsync();

        // Bounded, because _semaphore is held: a listener that never finishes would keep every later start waiting
        if (listener != null)
        {
            await tryUndoAsync(async () =>
                await listener.DisposeAsync().AsTask().WaitAsync(_runtime.DurabilitySettings.DrainTimeout));
        }

        receiver?.Dispose();
    }

    private async Task tryUndoAsync(Func<ValueTask> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error stopping the listener for {Uri} after a start that did not finish", Uri);
        }
    }

    private async ValueTask buildAndStartListenerAsync()
    {
        // GH-5926. Back pressure paused this listener in place, so pick it back up rather than build another beside it
        if (await tryResumeInPlaceAsync()) return;

        // GH-5964. The listener an error policy pause let go of finishes stopping before another one is built
        await waitForDetachedStopAsync();

        // GH-5257. A restarted listener's retries must not see the last stop's signal
        _pipeline.ResetStopping();

        if (_runtime.DurabilitySettings.Mode == DurabilityMode.Balanced
            && _runtime.Restrictions.IsPaused(Uri))
        {
            // GH-7156. Not a start: a pause that left the slot's companion queue working still has, and the stop that gives
            // the slot up has to drain it
            Status = ListeningStatus.GloballyLatched;
            _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));
            _logger.LogInformation(
                "Listener at {Uri} is not being started because of an existing agent restriction", Uri);
            return;
        }

        _companionLeftRunning = false;

        // CritterWatch#942 — never re-attach a listener to a terminally faulted receiver. A faulted
        // block (jasperfx#506) rejects every post and its QueueCount freezes, so reusing it turns a
        // restart into a zombie: the receive loop polls, fails to enqueue, and (for brokers that
        // settle at receipt) drops messages, forever. Rebuild instead.
        //
        // GH-4191: detect through Unwrap(), for the same reason ReceiverHasFaulted does. Unlike that flag this
        // half is mode-independent -- it is reached on any restart, not only via BackPressureAgent -- so before
        // this a wrapped faulted receiver was re-attached to a fresh listener on every restart.
        if (_receiver?.Unwrap() is IFaultTrackingReceiver { HasFaulted: true } faulted)
        {
            _logger.LogWarning(
                "The receiver for {Uri} had terminally faulted and is being rebuilt before the listener restarts",
                Uri);

            // Deliberately disposing the UNWRAPPED receiver rather than the outer one. The wrappers hold nothing
            // of their own -- they forward Dispose() to Inner -- but they are IDisposable only, so disposing the
            // outer would silently take the sync branch below and skip DurableReceiver.DisposeAsync entirely.
            // Nulling the field drops the wrappers, and the rebuild below re-applies both of them.
            _receiver = null;
            try
            {
                if (faulted is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync();
                }
                else
                {
                    ((IDisposable)faulted).Dispose();
                }
            }
            catch (Exception e)
            {
                _logger.LogInformation(e, "Error disposing the faulted receiver for {Uri}", Uri);
            }
        }

        _receiver ??= Endpoint.MaybeWrapReceiver(await buildReceiverAsync());

        // If this endpoint is part of a global partitioned topology, swap receiver to bridge to local queue
        if (Endpoint.GlobalPartitionLocalQueueUri != null)
        {
            var localQueue = _runtime.Endpoints.AgentForLocalQueue(Endpoint.GlobalPartitionLocalQueueUri) as ILocalQueue;
            if (localQueue != null)
            {
                // The companion queue executes rows parked at TWO addresses: its own, for messages that took
                // GlobalPartitionedRoute's local shortcut, and this slot's, for messages a durable database-backed
                // slot popped out of its shard queue table (GH-4288 stamps those at the slot's address). The
                // companion queue's drain on a handoff (GH-4777) can only release addresses it knows about, so
                // tell it the slot's -- before the restart below, so a rebuilt receiver carries it too.
                //
                // GH-6502. With listen-only slot sets (GH-6499), slot i of several transports bridges into this one
                // companion queue. Its slot address is always the publish target's slot, whichever of them starts first
                // or last, and every listen-only slot's address is released alongside it: rows that arrived through a
                // listen-only slot are written at that slot's own address.
                if (localQueue is DurableLocalQueue durableCompanion)
                {
                    var publishTarget = Endpoint.PublishTargetSlot ?? Endpoint;
                    durableCompanion.SetPartitionSlots(publishTarget.Uri,
                        publishTarget.ListenOnlySlots.Select(x => x.Uri).ToArray());
                }

                // GH-4777. A previous loss of this slot drained the companion queue's receiver, and
                // DurableReceiver has no unlatch -- so without rebuilding it here, re-acquiring the slot would
                // hand the bridge a dead queue that silently executes nothing. Conditional on the status so a
                // first start keeps the receiver its constructor already built, and so this does not publish a
                // spurious Accepting ListenerState on every restart.
                if (localQueue is IListenerCircuit { Status: not ListeningStatus.Accepting } companionCircuit)
                {
                    await companionCircuit.StartAsync();
                }

                // GH-4288. A durable database-backed queue (sharded SQL Server / PostgreSQL slots) moves
                // each envelope into the inbox as part of the dequeue itself, so the bridge has to mark
                // the envelopes as already persisted or the companion local queue's DurableReceiver
                // stores them a second time -- a DuplicateIncomingEnvelopeException per message and
                // every one of them permanently parked in the inbox instead of executed.
                var alreadyPersisted = Endpoint is IDatabaseBackedEndpoint && Endpoint.Mode == EndpointMode.Durable;
                _receiver = new GlobalPartitionedReceiverBridge(localQueue, alreadyPersisted, Endpoint);

                // GH-6255. A slot of the actor topology: this node now owns the slot's actors. A resume of a listener
                // that never gave the slot up changes nothing
                if (!Endpoint.IsListenOnlyGlobalPartitionSlot && localQueue is IListenerCircuit { Endpoint.ActorSlot: { } actorSlot })
                {
                    await actorSlot.AcquiredAsync(_runtime);
                }
            }
        }
        // If there are global partitioned topologies and this is NOT a paired endpoint, intercept matching messages
        // GH-4191: the `is not GlobalPartitionedInterceptor` guard. Unlike the `??=` above, this wrap used to be
        // unconditional -- and StartAsync is also the back pressure RESUME path. MarkAsTooBusyAndStopReceivingAsync
        // deliberately keeps _receiver alive (the queue it holds is exactly what has to drain before the listener
        // resumes) and only drops the Listener, so every latch/resume cycle added another interceptor layer, with
        // nothing ever removing one. Each layer only delegates, so it was never wrong -- just an unbounded chain
        // whose per-message cost grew with the number of cycles the endpoint had been through.
        else if (_runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Count > 0
                 && !Endpoint.UsedInShardedTopology
                 && Endpoint.Uri.Scheme != "local"
                 && _receiver is not GlobalPartitionedInterceptor)
        {
            _receiver = new GlobalPartitionedInterceptor(_receiver, _runtime, Endpoint);
        }

        // A durable receiver counts as working at its address from before its listener can claim a single row there
        // -- a database-backed listener's dequeue claims it before the receiver ever sees it -- so a previous
        // receiver's drain at the same address cannot hand that row back to the cluster underneath it. Waits out a
        // blanket release of the address that is already in flight. See DurableReceiverRegistry.
        if (_receiver.Unwrap() is DurableReceiver durable)
        {
            await durable.ActivateAsync();
        }

        // GH-7132. A slot's listener starts receiving as it is built, before the catch-up below has begun, and the old owner
        // may still have messages of the slot to hand back. A listener that reports its reads reads nothing until then
        Endpoint.GlobalPartitionCatchUpPending = Endpoint.IsGlobalPartitionSlotThatCatchesUp;
        try
        {
            if (Endpoint.ListenerCount > 1)
            {
                var listeners = new List<IListener>(Endpoint.ListenerCount);
                try
                {
                    for (var i = 0; i < Endpoint.ListenerCount; i++)
                    {
                        var listener = await Endpoint.BuildListenerAsync(_runtime, _receiver);
                        listeners.Add(listener);
                    }
                }
                finally
                {
                    // GH-7129. Those that were built before one failed are receiving, and have to be stopped
                    Listener = new ParallelListener(Uri, listeners);
                }
            }
            else
            {
                Listener = await Endpoint.BuildListenerAsync(_runtime, _receiver);
            }

            assertLeaseRenewalContract(Listener);

            // GH-7020. Before the status says Accepting, which is what lets GlobalPartitionedRoute take the local shortcut
            await beginGlobalPartitionCatchUpAsync();
        }
        finally
        {
            Endpoint.GlobalPartitionCatchUpPending = false;
        }

        Status = ListeningStatus.Accepting;
        _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

        _logger.LogInformation("Started message listening at {Uri}", Uri);

        startInboxRecoveryIfNecessary();
    }

    /// <summary>
    /// GH-4048. A NativeAck endpoint on a transport that puts a clock on an unsettled delivery MUST build a
    /// lease-renewing listener. Without one, the delivery expires while the envelope is still sitting in an
    /// execution lane and the broker redelivers it -- so the endpoint is a silent duplicate generator by
    /// construction, not merely at risk under load. Failing at startup is the same treatment GH-3712 gave
    /// silently-ignored listener settings.
    /// </summary>
    private void assertLeaseRenewalContract(IListener? listener)
    {
        if (Endpoint.Mode != EndpointMode.NativeAck) return;
        if (!Endpoint.holdsExpiringLease) return;
        if (listener == null) return;

        foreach (var inner in flatten(listener))
        {
            if (inner is ISupportLeaseRenewal) continue;

            throw new InvalidOperationException(
                $"The listener for endpoint {Uri} ({inner.GetType().FullName}) is using EndpointMode.NativeAck on a transport whose unsettled deliveries expire, but it does not implement {nameof(ISupportLeaseRenewal)}. " +
                "Under NativeAck a delivery stays unsettled for lane queue time plus handler time, so the broker's lease has to be renewed for the whole time the envelope is queued. " +
                $"Implement {nameof(ISupportLeaseRenewal)} on the listener, or override Endpoint.holdsExpiringLease to false if this transport really does not expire an unsettled delivery.");
        }
    }

    private static IEnumerable<IListener> flatten(IListener listener)
    {
        switch (listener)
        {
            case ParallelListener parallel:
                foreach (var inner in parallel.InnerListeners)
                foreach (var leaf in flatten(inner))
                {
                    yield return leaf;
                }

                break;

            case CompoundListener compound:
                foreach (var inner in compound.Inner)
                foreach (var leaf in flatten(inner))
                {
                    yield return leaf;
                }

                break;

            default:
                yield return listener;
                break;
        }
    }

    /// <summary>
    /// GH-3590: a durable listener that is only ever active on a single node (Exclusive or PinnedToLeader) can
    /// not rely on the per-database durability agent to recover its dormant inbox messages, because that agent
    /// is assigned per database and routinely lands on a different node. Such a listener owns its own inbox
    /// recovery for as long as it is the active listener.
    ///
    /// <para>GH-4776 adds a second, independent loop: a global partition slot also owns recovery for its
    /// companion local queue. The two are deliberately separate loops rather than one sweeping both addresses,
    /// because <see cref="ListenerInboxRecovery.DeterminePageSize"/> sizes each page against the status and
    /// queue depth of the specific circuit it is feeding.</para>
    /// </summary>
    private void startInboxRecoveryIfNecessary()
    {
        if (recoversOwnInbox())
        {
            _inboxRecovery?.SafeDispose();
            _inboxRecovery = new ListenerInboxRecoveryLoop(_runtime, this, _logger, mayRecoverInbox,
                catchingUp: isCatchingUp, heldBack: waitsForTheOldOwner, startPass: startRecoveryPass,
                foundNothingSince: pass => Endpoint.GlobalPartitionCatchUp?.RecoveryFoundNothing(false, pass),
                passFinished: pass => Endpoint.GlobalPartitionCatchUp?.RecoveryPassFinished(false, pass));
        }

        startCompanionQueueInboxRecoveryIfNecessary();
    }

    private bool recoversInboxAtAll() =>
        _runtime.Options.Durability.DurabilityAgentEnabled && _runtime.Storage is not NullMessageStore;

    private bool recoversOwnInbox() =>
        recoversInboxAtAll() && Endpoint is { Mode: EndpointMode.Durable, IsSingleNodeListener: true };

    // The durable companion queue whose inbox recovery this listener owns, if it owns one. See below
    private IListenerCircuit? companionQueueToRecover()
    {
        if (!recoversInboxAtAll()) return null;

        // Null on a native-ack topology, which has no companion queue at all, and on every endpoint outside a
        // global partitioned topology.
        if (Endpoint.GlobalPartitionLocalQueueUri == null) return null;

        // GH-6501. A listen-only slot runs on the same node as the publish target's slot with its index, and that slot's
        // listener owns the companion queue's recovery. A second loop over the same companion queue would race it
        if (Endpoint.IsListenOnlyGlobalPartitionSlot) return null;

        // A buffered companion queue writes no inbox rows, so there is nothing for a sweep to find.
        return _runtime.Endpoints.AgentForLocalQueue(Endpoint.GlobalPartitionLocalQueueUri) is IListenerCircuit
            { Endpoint.Mode: EndpointMode.Durable } companion
            ? companion
            : null;
    }

    /// <summary>
    /// GH-7020. On a slot whose listener reports its reads of the slot's queue (the PostgreSQL and SQL Server database
    /// queues), this node keeps sending the slot's messages through the queue until it has read everything that was
    /// waiting there and recovered whatever the old owner handed back. See <see cref="GlobalPartitionCatchUp" />.
    /// Begun on every start, the resume after back pressure included: whatever was sent while this listener was not
    /// accepting went through the queue too
    /// </summary>
    private async Task beginGlobalPartitionCatchUpAsync()
    {
        // GH-7132. The same test the slot's listener reads nothing before this has begun by
        if (!Endpoint.IsGlobalPartitionSlotThatCatchesUp) return;

        // GH-7122. A listener that does not report its reads catches up by a round trip through the queue, if the queue
        // delivers in order to its one consumer. Anywhere else a round trip proves nothing, and the slot takes the shortcut
        // as soon as it listens
        if (Listener is not IReportGlobalPartitionReads reader)
        {
            if (Endpoint.DeliversInOrderToOneConsumer) await beginRoundTripCatchUpAsync();
            return;
        }

        var catchUp = Endpoint.GlobalPartitionCatchUp ??= new GlobalPartitionCatchUp(Endpoint, _runtime);
        var companion = companionQueueToRecover();
        var recoversSlot = recoversOwnInbox();

        // GH-7132. The addresses the old owner hands this slot's messages back at, and this node recovers them from
        var handBackAddresses = new List<Uri>(2);
        if (recoversSlot) handBackAddresses.Add(Endpoint.Uri);
        if (companion != null) handBackAddresses.Add(companion.Endpoint.Uri);

        catchUp.Begin(recoversSlot, companion != null, handBackAddresses.Count > 0);
        reader.CatchUp = catchUp;

        // The usual case, a slot with nothing waiting for it: caught up at once, so the node takes the shortcut from its
        // first message. One read of the inbox per address for the old owner's messages, then one of the queue and one
        // of the inbox per address, the reads the catch-up waits for
        try
        {
            // GH-7132. First, whether the old owner still holds messages of the slot. If it does, the slot waits for it in
            // the background, reading and recovering nothing meanwhile, and the listener reads again as the wait ends
            var handedBack = await catchUp.WaitForTheOldOwnerAsync(handBackAddresses, reader.ReadAgain,
                _runtime.Cancellation);

            // GH-7126. The listener's first read may have finished before the catch-up began, and did not count. Without
            // this its next read, the one that counts, was a whole polling interval away
            reader.ReadAgain();

            var started = catchUp.StartRead(1);
            if (await reader.QueueIsEmptyAsync(_runtime.Cancellation)) catchUp.FinishRead(started, 0);

            if (handedBack)
            {
                var pass = catchUp.StartRecoveryPass();
                if (recoversSlot && await ListenerInboxRecovery.NothingToRecoverAsync(_runtime, Endpoint))
                {
                    catchUp.RecoveryFoundNothing(false, pass);
                }

                pass = catchUp.StartRecoveryPass();
                if (companion != null && await ListenerInboxRecovery.NothingToRecoverAsync(_runtime, companion.Endpoint))
                {
                    catchUp.RecoveryFoundNothing(true, pass);
                }
            }
        }
        catch (Exception e)
        {
            // The listener's own reads and the recovery loops catch it up instead
            _logger.LogDebug(e, "Could not tell whether anything is waiting for global partition slot {Uri}", Uri);
        }
    }

    /// <summary>
    /// GH-7122. A broker can't say whether the slot's queue is empty, so a slot whose listener does not report its reads, on
    /// a queue that delivers in order to one consumer (<see cref="Endpoint.DeliversInOrderToOneConsumer" />), catches up by
    /// a round trip: until a message this node routed through the queue has come back through this listener
    /// (and every other one routed since), the slot's messages go through the queue behind whatever waited there. Begun on
    /// every start, so after a slot moves and after a pause alike. Costs one trip through the broker after each start
    /// </summary>
    private async Task beginRoundTripCatchUpAsync()
    {
        var catchUp = Endpoint.GlobalPartitionCatchUp ??= new GlobalPartitionCatchUp(Endpoint, _runtime);
        var companion = companionQueueToRecover();
        var recoversSlot = recoversOwnInbox();

        var handBackAddresses = new List<Uri>(2);
        if (recoversSlot) handBackAddresses.Add(Endpoint.Uri);
        if (companion != null) handBackAddresses.Add(companion.Endpoint.Uri);

        catchUp.Begin(recoversSlot, companion != null, handBackAddresses.Count > 0, roundTrip: true);

        try
        {
            // A broker listener can't be held still, so the wait for the old owner (GH-7132) only keeps the shortcut off
            var handedBack = await catchUp.WaitForTheOldOwnerAsync(handBackAddresses, static () => { },
                _runtime.Cancellation);

            if (handedBack)
            {
                var pass = catchUp.StartRecoveryPass();
                if (recoversSlot && await ListenerInboxRecovery.NothingToRecoverAsync(_runtime, Endpoint))
                {
                    catchUp.RecoveryFoundNothing(false, pass);
                }

                pass = catchUp.StartRecoveryPass();
                if (companion != null && await ListenerInboxRecovery.NothingToRecoverAsync(_runtime, companion.Endpoint))
                {
                    catchUp.RecoveryFoundNothing(true, pass);
                }
            }
        }
        catch (Exception e)
        {
            // The recovery loops catch it up instead
            _logger.LogDebug(e, "Could not tell whether anything is waiting for global partition slot {Uri}", Uri);
        }
    }

    /// <summary>
    /// GH-4776. A global partition's companion local queue cannot rely on the per-database durability agent
    /// either, and for a sharper reason than GH-3590: the agent would succeed. That <c>local://</c> address is
    /// live on every node -- <c>LocalQueue.IsSingleNodeListener</c> is deliberately false (GH-3856) and
    /// <c>FindListenerCircuit</c> builds a circuit for any local scheme -- so a replayed dead letter or a
    /// released backlog parked at that address was recovered straight into the agent node's own companion queue
    /// and executed there, beside the slot's real owner and under the same group id.
    ///
    /// <para>So the companion queue's recovery is pinned to the SLOT, whose exclusive listener this agent is.
    /// It starts when the slot is acquired and <see cref="stopInboxRecovery"/> kills it when the slot moves on,
    /// which is exactly the lifetime during which this node is the one allowed to execute those messages.
    /// Nothing recovers the rows while no node owns the slot, and that is the same bargain every exclusive
    /// listener already makes: they wait at <c>owner_id = 0</c> rather than running in the wrong place.</para>
    /// </summary>
    private void startCompanionQueueInboxRecoveryIfNecessary()
    {
        if (companionQueueToRecover() is not { } companion) return;

        _companionInboxRecovery?.SafeDispose();
        _companionInboxRecovery = new ListenerInboxRecoveryLoop(_runtime, companion, _logger, mayRecoverInbox,
            catchingUp: isCatchingUp, heldBack: waitsForTheOldOwner, startPass: startRecoveryPass,
            foundNothingSince: pass => Endpoint.GlobalPartitionCatchUp?.RecoveryFoundNothing(true, pass),
            passFinished: pass => Endpoint.GlobalPartitionCatchUp?.RecoveryPassFinished(true, pass));
    }

    // GH-7126
    private bool isCatchingUp() => Endpoint.GlobalPartitionCatchUp is { IsCaughtUp: false };

    // GH-7132
    private bool waitsForTheOldOwner() => Endpoint.GlobalPartitionCatchUp is { IsCaughtUp: false, WaitsForTheOldOwner: true };

    private long startRecoveryPass() => Endpoint.GlobalPartitionCatchUp?.StartRecoveryPass() ?? 0;

    /// <summary>
    /// GH-6331. A fenced listener that is waiting for its lock, or has lost it, is not the owner as far as the
    /// database is concerned, so it recovers nothing, for its own address or its companion queue's: the node that
    /// holds the lock may still be working through those messages.
    /// </summary>
    private bool holdsFence() => FenceStatus.AllowsExclusiveWork();

    // GH-7105. The same goes for an actor slot while its node does not know whether it still owns it: what its peers released
    // is for the new owner, which would otherwise handle newer messages of an actor ahead of the ones claimed here
    private bool mayRecoverInbox() => holdsFence() && !isActorSlotOutOfTouch();

    private bool isActorSlotOutOfTouch() =>
        Endpoint.GlobalPartitionLocalQueueUri != null &&
        _runtime.Endpoints.AgentForLocalQueue(Endpoint.GlobalPartitionLocalQueueUri) is IListenerCircuit
            { Endpoint.ActorSlot.IsOutOfTouch: true };

    private void stopInboxRecovery()
    {
        // GH-7132. A wait for the old owner of a slot this node no longer listens to
        Endpoint.GlobalPartitionCatchUp?.Stop();

        _inboxRecovery?.SafeDispose();
        _inboxRecovery = null;

        _companionInboxRecovery?.SafeDispose();
        _companionInboxRecovery = null;
    }

    /// <summary>
    /// GH-4777. Losing a global partition slot has to stop this node executing from the slot's companion local
    /// queue, and until now it did not. <see cref="StopAndDrainCoreAsync"/>'s two protective steps are
    /// <see cref="LatchReceiver"/> and <c>receiver.DrainAsync()</c>, and for a slot both are no-ops: the
    /// receiver is a <see cref="GlobalPartitionedReceiverBridge"/>, which is not an <c>IReceiverWrapper</c> (so
    /// <c>Unwrap()</c> stops there and the latch finds no <c>ILatchedReceiver</c>) and whose <c>DrainAsync</c>
    /// returns immediately. So the previous owner kept working through the backlog it already had while the
    /// gaining node started on new messages of the same group ids -- the exact intra-group concurrency that
    /// <see cref="LatchReceiver"/>'s own GH-3709 comment describes as already fixed for every other receiver.
    ///
    /// <para>The companion queue has a perfectly good latch-and-drain of its own; the handoff simply never
    /// reached it. <c>DurableReceiver.DrainAsync</c> waits for in-flight handlers and then releases whatever is
    /// still queued back to <c>AnyNode</c>, which is precisely "finish or release before the new owner starts".
    /// The released rows reach the new owner through the companion inbox recovery loop that GH-4776 pinned to
    /// the slot (<see cref="startCompanionQueueInboxRecoveryIfNecessary"/>) -- without that, releasing here
    /// would strand them.</para>
    ///
    /// <para>Reversible on purpose. <c>DurableReceiver</c> has <c>Latch()</c> and no unlatch, so a drained
    /// queue stays dead; <see cref="StartAsync"/> calls <c>StartAsync()</c> on the companion circuit when it
    /// re-installs the bridge, which builds a fresh receiver. Between the two, <c>Latched</c> makes
    /// <c>DurableLocalQueue</c> persist anything sent to it at <c>AnyNode</c> rather than execute it, so a
    /// stray send during the gap is recovered rather than lost.</para>
    /// </summary>
    private async Task drainCompanionQueueAsync()
    {
        // Null outside a global partitioned topology, and on a native-ack topology, which has no companion
        // queue to drain.
        if (Endpoint.GlobalPartitionLocalQueueUri == null) return;

        // GH-6501. A listen-only slot is stopped just before the publish target's slot with its index, by the same
        // agent, and that slot's stop drains the companion queue. Draining it here would leave the publish target's
        // slot bridging into a drained queue until it stopped too
        if (Endpoint.IsListenOnlyGlobalPartitionSlot) return;

        // Deliberately only the durable queue. A buffered companion queue holds nothing durably, so draining it
        // would discard its backlog rather than hand it over -- see the note on this in the GH-4777 tests.
        if (_runtime.Endpoints.AgentForLocalQueue(Endpoint.GlobalPartitionLocalQueueUri) is not DurableLocalQueue
            companion) return;

        try
        {
            _logger.LogInformation(
                "Draining the global partition companion queue {Companion} because this node is giving up slot {Slot}",
                companion.Uri, Uri);

            // GH-6257. A slot of the actor topology stops its own background work first, the reminder timer above
            // all, so nothing new goes into the mailboxes being drained
            if (companion.Endpoint.ActorSlot is { } releasing)
            {
                await releasing.ReleasingAsync(_runtime);
            }

            // Latch FIRST: DurableReceiver.DrainAsync only waits for in-flight handlers when it was already
            // latched (it reads _latched before setting it), so without this the drain would release the queued
            // remainder but still let the message currently executing overlap the new owner.
            companion.LatchReceiver();

            await ((IReceiver)companion).DrainAsync();
        }
        catch (Exception e)
        {
            // Not rethrown. A failed drain must not fail the agent's StopAsync -- an unconfirmed stop means
            // ReassignAgent never hands the slot on and it stops being served at all, which is worse than the
            // overlap this method exists to prevent.
            _logger.LogError(e,
                "Error draining the global partition companion queue {Companion} while giving up slot {Slot}",
                companion.Uri, Uri);
        }

        // GH-6255. A slot of the actor topology: forget the slot's actors only after the drain, so no handler of
        // theirs is still running here. A handler that outlived the drain timeout fails the version check when it
        // saves, and its message is retried on the slot's next owner
        if (companion.Endpoint.ActorSlot is { } actorSlot)
        {
            try
            {
                await actorSlot.ReleasedAsync(_runtime);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error releasing the actors of slot {Slot}", Uri);
            }
        }
    }

    public async ValueTask PauseAsync(TimeSpan pauseTime)
    {
        // Do NOT pre-latch the receiver here. PauseAsync may be called from within the
        // handler pipeline (e.g. via RateLimitContinuation → PauseListenerContinuation).
        // Pre-latching causes DrainAsync to wait for the ActionBlock to drain, which
        // deadlocks because the current message's execute frame is still on the call stack.

        // GH-5446. Not the breaker's pause, so the start that ends it is not a breaker recovery -- even when it
        // lands on a listener the breaker had paused first. The breaker's own pause goes through
        // PauseWithDrainAsync and leaves its pending reset alone.
        _circuitBreaker?.PauseSuperseded();

        // GH-5945. Nor is it an error policy's resume
        _errorPolicyPause.Superseded();

        await PauseCoreAsync(pauseTime, latchBeforeDrain: false);
    }

    /// <summary>
    /// GH-5945. <see cref="PauseAsync" /> for an error policy's (or a rate limit's) pause, which is reported to
    /// <c>IWolverineObserver.ListenerPaused</c> now and to <c>ListenerResumed</c> once the listener accepts again.
    /// Reached from inside the handler pipeline, so the same no-latch rule as <see cref="PauseAsync" /> applies.
    /// </summary>
    async ValueTask IPausesForErrorPolicy.PauseForErrorPolicyAsync(TimeSpan pauseTime, Exception? exception)
    {
        _circuitBreaker?.PauseSuperseded();
        await _errorPolicyPause.PausingAsync(pauseTime, exception);

        // GH-5964. Always raised from inside the handler pipeline, and for an Inline endpoint from inside the
        // transport's own delivery callback, so the listener's stop must not be waited on here
        await PauseCoreAsync(pauseTime, latchBeforeDrain: false, detachFromCaller: true);
    }

    public async ValueTask PauseWithDrainAsync(TimeSpan pauseTime)
    {
        // The circuit breaker's pause replaces any error policy pause, and reports its own end (GH-5446)
        _errorPolicyPause.Superseded();

        // Safe to fully drain here: this method is called from background threads
        // (circuit breaker), never from within the handler pipeline call stack.
        await PauseCoreAsync(pauseTime, latchBeforeDrain: true);
    }

    private async ValueTask PauseCoreAsync(TimeSpan pauseTime, bool latchBeforeDrain, bool detachFromCaller = false)
    {
        if (!tryBeginPause(out var pausing))
        {
            // GH-7102. A failure still in flight when this listener was stopped for good is reported afterwards
            _circuitBreaker?.Reset();
            return;
        }

        try
        {
            try
            {
                await StopAndDrainCoreAsync(latchBeforeDrain, detachFromCaller: detachFromCaller);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to drain outstanding messages in the listener for {Uri}", Uri);
            }

            _circuitBreaker?.Reset();

            // GH-3832 — a deliberate pause is not the same state as merely stopped, and not the same
            // as a back-pressure TooBusy latch. Both recover on their own, but on different triggers:
            // this one on the Restarter installed here, TooBusy only once the queue drains. Keeping
            // them distinct is what lets BackPressureAgent leave a paused listener alone.
            if (tryMarkAsPaused(() => restarterFor(pauseTime, CircuitBreakerResetReason.PauseTimeElapsed)))
            {
                _logger.LogInformation("Pausing message listening at {Uri}", Uri);
            }
        }
        finally
        {
            endPause(pausing);
        }
    }

    private Restarter restarterFor(TimeSpan pauseTime, CircuitBreakerResetReason reason) => new(
        () => startAsync(reason, resumingFromPause: true), pauseTime,
        () => Status == ListeningStatus.Paused && !_disposed, Uri, _logger, _runtime.Stopping);

    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async ValueTask PauseForInboxRecoveryAsync()
    {
        await TryPauseForInboxRecoveryAsync();
    }

    /// <summary>
    /// Stop receiving until a probe finds the main message store's inbox answering again. For a global partition slot the
    /// companion local queue keeps running: this node still owns the slot, and draining the queue would hand its backlog
    /// back to the inbox and out of order with what the listener receives once it is back (GH-7102).
    /// </summary>
    /// <returns>
    /// Is the listener that was running when this was called out of service, whoever stopped it? A broker takes back what
    /// such a listener had not settled. False leaves that to the caller.
    /// </returns>
    internal async Task<bool> TryPauseForInboxRecoveryAsync()
    {
        if (_disposed) return true;

        // The status is only read with the semaphore held. A listener that is just being built already receives, and still
        // reads as paused or stopped until its start is over, so a check out here would pause nothing
        await _semaphore.WaitAsync();
        try
        {
            if (Status == ListeningStatus.Accepting && Listener != null && tryBeginPause(out var pausing))
            {
                try
                {
                    await StopAndDrainCoreAsync(latchBeforeDrain: true);
                    _circuitBreaker?.Reset();

                    // GH-7102. Paused, like every other pause that ends by itself. It used to read as Stopped, which is
                    // also what a global partition slot this node does not own reads as
                    if (tryMarkAsPaused(() => new InboxHealthRestarter(this, _runtime, _logger,
                            () => startAsync(CircuitBreakerResetReason.ExplicitStart, resumingFromPause: true))))
                    {
                        _logger.LogWarning("Paused listener at {Uri} — inbox database unavailable", Uri);
                    }
                }
                finally
                {
                    endPause(pausing);
                }
            }

            if (Status != ListeningStatus.Accepting) return true;

            lock (_backPressureGate)
            {
                return _givenUp;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    // GH-6932. 1 while this listener is paused because the message store could not take the writes that settle its
    // failed deliveries, until the start that ends the pause
    private int _pausedForStoreOutage;

    // GH-6932. Guards _storeRecovery and _unreleased
    private readonly object _storeRecoveryGate = new();
    private StoreRecoveryProbe? _storeRecovery;

    // GH-6932 / GH-6933. Recovered envelopes this listener handed back while the store could not release their inbox
    // rows, released in one batch once the store answers again
    private List<UnreleasedEnvelope> _unreleased = [];

    /// <summary>GH-6932. Is this listener paused until the message store comes back?</summary>
    internal bool IsPausedForStoreOutage => Volatile.Read(ref _pausedForStoreOutage) == 1;

    /// <summary>GH-6932. Test seam: the recovered envelopes waiting for the store to release their inbox rows</summary>
    internal int UnreleasedCount
    {
        get
        {
            lock (_storeRecoveryGate) return _unreleased.Count;
        }
    }

    /// <summary>
    /// GH-6932. The message store could not take the write that settles a failed delivery (a scheduled retry or a dead
    /// letter), and does not answer a probe either. The delivery was handed back to the broker; pause this listener
    /// rather than receive more messages whose failures cannot be stored, and start it again once the store answers.
    /// Only the first call of an outage pauses and logs; the rest find the pause already in place. Reached from inside
    /// the handler pipeline, so the stop is detached from the caller as an error policy's pause is (GH-5964).
    /// </summary>
    internal async ValueTask PauseForStoreOutageAsync(IMessageStore store, Exception cause)
    {
        if (Interlocked.CompareExchange(ref _pausedForStoreOutage, 1, 0) != 0) return;

        if (_disposed || Status != ListeningStatus.Accepting)
        {
            // Stopping, latched or already paused for something else: nothing here to pause
            Volatile.Write(ref _pausedForStoreOutage, 0);
            return;
        }

        _circuitBreaker?.PauseSuperseded();
        _errorPolicyPause.Superseded();

        _logger.LogWarning(cause,
            "Pausing the listener at {Uri} because the message store is unavailable and cannot store the retries or dead letters of failed messages. Those messages are handed back to the broker, and the listener starts again once the store answers",
            Uri);

        if (!tryBeginPause(out var pausing))
        {
            Volatile.Write(ref _pausedForStoreOutage, 0);
            return;
        }

        try
        {
            try
            {
                await StopAndDrainCoreAsync(latchBeforeDrain: false, detachFromCaller: true);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to drain outstanding messages in the listener for {Uri}", Uri);
            }

            _circuitBreaker?.Reset();

            // The store's recovery is what ends this pause, not a timer
            if (!tryMarkAsPaused(null))
            {
                Volatile.Write(ref _pausedForStoreOutage, 0);
                return;
            }
        }
        finally
        {
            endPause(pausing);
        }

        ensureStoreRecoveryProbe(store);

        // Reported like an error policy's pause, with the store's failure as the cause. It lasts until the store answers,
        // so its pause time is Timeout.InfiniteTimeSpan
        try
        {
            await _runtime.Observer.ListenerPaused(Endpoint, Timeout.InfiniteTimeSpan, cause);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error reporting the store outage pause of the listener at {Uri}", Uri);
        }
    }

    /// <summary>
    /// GH-6932 / GH-6933. A recovered envelope whose inbox row could not be released back to any node when it was
    /// handed back. Released with the others once the store answers again, rather than left owned by this live node
    /// until <see cref="DurabilitySettings.InboxStaleTime" />.
    /// </summary>
    internal void RememberUnreleased(Envelope envelope, IMessageStore store, bool attemptsIncremented)
    {
        lock (_storeRecoveryGate)
        {
            _unreleased.Add(new UnreleasedEnvelope(envelope, store, attemptsIncremented));
        }

        if (!_disposed) ensureStoreRecoveryProbe(store);
    }

    private void ensureStoreRecoveryProbe(IMessageStore store)
    {
        lock (_storeRecoveryGate)
        {
            if (_disposed || _storeRecovery != null) return;
            _storeRecovery = new StoreRecoveryProbe(store, recoverFromStoreOutageAsync, _runtime.DurabilitySettings,
                _logger, Uri);
        }
    }

    private async Task recoverFromStoreOutageAsync()
    {
        lock (_storeRecoveryGate)
        {
            // This probe has finished; anything that fails from here on starts a new one
            _storeRecovery = null;
        }

        await releaseUnreleasedAsync();

        lock (_backPressureGate)
        {
            if (!IsPausedForStoreOutage || Status != ListeningStatus.Paused || _disposed || _givenUp) return;

            // GH-7148. Starts it at once, and keeps trying when that fails
            _restarter?.SafeDispose();
            _restarter = restarterFor(TimeSpan.Zero, CircuitBreakerResetReason.ExplicitStart);
        }
    }

    private async Task releaseUnreleasedAsync()
    {
        List<UnreleasedEnvelope> unreleased;
        lock (_storeRecoveryGate)
        {
            if (_unreleased.Count == 0) return;
            unreleased = _unreleased;
            _unreleased = [];
        }

        foreach (var group in unreleased.GroupBy(x => x.Store, ReferenceEqualityComparer.Instance))
        {
            var store = (IMessageStore)group.Key!;
            var items = group.ToArray();

            try
            {
                foreach (var item in items.Where(x => !x.AttemptsIncremented))
                {
                    await store.Inbox.IncrementIncomingEnvelopeAttemptsAsync(item.Envelope);
                    item.AttemptsIncremented = true;
                }

                // One batch, so the store's own chunking applies
                // GH-7151. Only what this node still owns: after a long outage its peers may have handed the rows on already
                await store.ReleaseClaimedIncomingAsync(_runtime.DurabilitySettings.AssignedNodeNumber,
                    items.Select(x => x.Envelope).ToArray());

                _logger.LogInformation(
                    "Released the inbox rows of {Count} recovered envelope(s) handed back at {Uri} while the message store was unavailable",
                    items.Length, Uri);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Could not release the inbox rows of {Count} recovered envelope(s) handed back at {Uri}. Trying again once the message store answers",
                    items.Length, Uri);

                lock (_storeRecoveryGate)
                {
                    _unreleased.AddRange(items);
                }

                ensureStoreRecoveryProbe(store);
            }
        }
    }

    private async ValueTask endStoreOutagePauseAsync()
    {
        if (Interlocked.Exchange(ref _pausedForStoreOutage, 0) != 1) return;

        _logger.LogWarning("Resumed the listener at {Uri}: the message store is available again", Uri);

        try
        {
            await _runtime.Observer.ListenerResumed(Endpoint);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error reporting the resume of the listener at {Uri} after a store outage", Uri);
        }
    }

    private sealed class UnreleasedEnvelope(Envelope envelope, IMessageStore store, bool attemptsIncremented)
    {
        public Envelope Envelope { get; } = envelope;
        public IMessageStore Store { get; } = store;
        public bool AttemptsIncremented { get; set; } = attemptsIncremented;
    }

    public async ValueTask MarkAsTooBusyAndStopReceivingAsync()
    {
        if (Status != ListeningStatus.Accepting || Listener == null)
        {
            return;
        }

        await _semaphore.WaitAsync();
        if (Status != ListeningStatus.Accepting || Listener == null)
        {
            _semaphore.Release();
            return;
        }

        try
        {
            using var activity = WolverineTracing.ActivitySource.StartActivity(WolverineTracing.PausingListener);
            activity?.SetTag(WolverineTracing.EndpointAddress, Listener.Address);
            activity?.SetTag(WolverineTracing.StopReason, WolverineTracing.TooBusy);

            // GH-5926. A listener that settles each delivery once it finishes pauses in place: stopping it would hand
            // the backlog this node is still working through back to the broker. It keeps its Listener, so any stop
            // while latched still stops and disposes it, and the resume picks it back up
            if (await tryPauseInPlaceAsync(Listener))
            {
                Status = ListeningStatus.TooBusy;
                _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

                _logger.LogInformation("Marked listener at {Uri} as too busy and paused receiving, keeping its broker connection. The current local message count is {LocalCount}, and the BufferingLimits are set to {BufferingLimits}. You may want to increase the buffering limits", Uri, QueueCount, Endpoint.BufferingLimits);
                return;
            }

            try
            {
                await Listener.StopAsync();
                await Listener.DisposeAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to cleanly stop the listener for {Uri}", Uri);
            }

            Listener = null;

            Status = ListeningStatus.TooBusy;
            _runtime.Tracker.Publish(new ListenerState(Uri, Endpoint.EndpointName, Status));

            _logger.LogInformation("Marked listener at {Uri} as too busy and stopped receiving. The current local message count is {LocalCount}, and the BufferingLimits are set to {BufferingLimits}. You may want to increase the buffering limits", Uri, QueueCount, Endpoint.BufferingLimits);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async ValueTask<IReceiver> buildReceiverAsync()
    {
        switch (Endpoint.Mode)
        {
            case EndpointMode.Durable:
                var receiver = new DurableReceiver(Endpoint, _runtime, _pipeline);

                // F16. Skips the sweep while the previous receiver at this address is still finishing work after
                // a pause or restart; that receiver hands back what it abandoned itself
                await receiver.ClearInFlightIncomingAsync();
                return receiver;

            case EndpointMode.Inline:
                return new InlineReceiver(Endpoint, _runtime, _pipeline);

            case EndpointMode.BufferedInMemory:
                return new BufferedReceiver(Endpoint, _runtime, _pipeline);

            case EndpointMode.NativeAck:
                return new NativeAckReceiver(Endpoint, _runtime, _pipeline);

            default:
                throw new ArgumentOutOfRangeException(nameof(Endpoint.Mode), Endpoint.Mode,
                    $"Unknown {nameof(EndpointMode)} for the listening endpoint at {Endpoint.Uri}");
        }
    }
}

internal class Restarter : IDisposable
{
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaximumRetry = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _cancellation;
    private readonly Task _task;

    /// <param name="restart">
    /// GH-5446. A callback rather than the circuit's StartAsync, so the circuit can tell the start a pause's own timer
    /// makes (a breaker recovering after PauseTime) from an explicit one
    /// </param>
    /// <param name="pauseTime">How long to wait before the first try</param>
    /// <param name="stillPaused">
    /// GH-7148. Asked after a start that failed, and before the next try: somebody may have started or stopped it since
    /// </param>
    /// <param name="uri">What is paused, for the log</param>
    /// <param name="logger"></param>
    /// <param name="stopping">Cancelled when the application stops</param>
    public Restarter(Func<ValueTask> restart, TimeSpan pauseTime, Func<bool> stillPaused, Uri uri, ILogger logger,
        CancellationToken stopping)
    {
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var token = _cancellation.Token;
        _task = DetachedTask.Run(() => restartAsync(restart, pauseTime, stillPaused, uri, logger, token));
    }

    // GH-7148. One failed start used to be the end of it, without a word in the log: a broker out of reach at the moment the
    // pause was over left the listener paused until somebody restarted it
    private static async Task restartAsync(Func<ValueTask> restart, TimeSpan pauseTime, Func<bool> stillPaused, Uri uri,
        ILogger logger, CancellationToken token)
    {
        try
        {
            await Task.Delay(pauseTime, token);

            for (var retry = FirstRetry; !token.IsCancellationRequested; retry = longer(retry))
            {
                try
                {
                    await restart();
                    return;
                }
                catch (Exception e)
                {
                    if (token.IsCancellationRequested) return;

                    if (!stillPaused())
                    {
                        logger.LogError(e, "Error while ending the pause of {Uri}", uri);
                        return;
                    }

                    logger.LogWarning(e, "The pause of {Uri} is over, but it could not start again. Trying again in {Delay}",
                        uri, retry);
                }

                await Task.Delay(retry, token);
                if (!stillPaused()) return;
            }
        }
        catch (OperationCanceledException)
        {
            // Started or stopped by somebody else, or paused anew
        }
    }

    private static TimeSpan longer(TimeSpan retry) =>
        TimeSpan.FromMilliseconds(Math.Min(retry.TotalMilliseconds * 1.5, MaximumRetry.TotalMilliseconds));

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        _task.SafeDispose();
    }
}

internal class InboxHealthRestarter : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _task;

    // GH-7102. restart, as for Restarter: the listener has to be able to tell the end of its own pause from an explicit
    // start, which also brings back a listener that was given up during the pause
    public InboxHealthRestarter(IListenerCircuit parent, IWolverineRuntime runtime, ILogger logger,
        Func<ValueTask>? restart = null)
    {
        // GH-4650. Detached, so the probe's store calls and the listener it restarts do not land under
        // whatever activity the retry-block worker that paused the listener happened to carry.
        _task = DetachedTask.Run(() => ProbeLoopAsync(parent, runtime, logger, restart ?? parent.StartAsync, _cancellation.Token));
    }

    private static async Task ProbeLoopAsync(
        IListenerCircuit parent, IWolverineRuntime runtime, ILogger logger, Func<ValueTask> restart, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var maxDelay = TimeSpan.FromSeconds(30);

        // GH-4658. Probe the MAIN store only. Since GH-4435 a listener pauses for inbox recovery only when
        // the failure reached the main store -- a tenant database refusing a write defers those envelopes
        // and leaves the listener running -- so the main store is the only thing whose health this probe is
        // deciding. MultiTenantedMessageStore.ReleaseIncomingAsync fans out over Main AND every active
        // tenant database and throws if ANY of them refuses, so probing the composite store held a listener
        // paused for the whole of an unrelated tenant's outage, long after the main store had come back.
        var inbox = (runtime.Storage is MultiTenantedMessageStore multiTenanted
            ? multiTenanted.Main
            : runtime.Storage).Inbox;

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                // Lightweight probe — releases 0 rows but exercises DB connection.
                //
                // GH-4739. THIS CALL MUST REMAIN A GENUINE DATABASE ROUND-TRIP. Owner 0 can never own a
                // row (0 IS the unowned marker), and since GH-4739 the release statement also carries
                // `owner_id <> 0`, so the predicate is now contradictory and SQL Server folds it to a
                // trivial plan: an empty seek of the owner index, no update locks over the table, and still
                // a real connection + execute that still throws when the store is unreachable. Measured at
                // 2 logical reads against 223 for a 20k-row inbox. That is strictly better than what this
                // used to be -- a full inbox scan taking U-locks against a database already struggling.
                //
                // Do NOT "optimize" this by short-circuiting ReleaseIncomingAsync on ownerId == 0. The probe
                // would then always succeed and restart listeners over a dead database. Negative control:
                // src/Testing/CoreTests/Transports/inbox_health_probe_4658.cs.
                await inbox.ReleaseIncomingAsync(0, new Uri("wolverine://inbox-health-probe"));

                logger.LogInformation("Inbox available again for {Uri}. Restarting listener.", parent.Endpoint.Uri);
                await restart();
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Inbox still unavailable for {Uri}. Retrying in {Delay}.", parent.Endpoint.Uri, delay);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 1.5, maxDelay.TotalMilliseconds));
            }
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        _task.SafeDispose();
    }
}

internal class RetryOnInlineChannelCallback : IRecoveredEnvelopeListener
{
    private readonly IListener _inner;
    private readonly IWolverineRuntime _runtime;

    public RetryOnInlineChannelCallback(IListener inner, IWolverineRuntime runtime)
    {
        _inner = inner;
        _runtime = runtime;
    }

    public IHandlerPipeline? Pipeline => _inner.Pipeline;
    public async ValueTask CompleteAsync(Envelope envelope)
    {
        try
        {
            // GH-6932. The store that holds the row, as DeferAsync releases it from
            await (envelope.Store ?? _runtime.Storage).Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        }
        catch (Exception e)
        {
            _runtime.Logger.LogError(e, "Error trying to mark a message as handled in the transactional inbox");
        }

        // GH-5363. A ParallelListener (ListenerCount > 1) forwards Complete to envelope.Listener, which is
        // this callback, so forwarding would recurse forever. An envelope recovered from storage has no broker
        // delivery on a ParallelListener to settle anyway.
        if (_inner is ParallelListener) return;

        await _inner.CompleteAsync(envelope);
    }

    /// <summary>
    /// GH-6933. An envelope recovered from storage has no broker delivery to hand back, so its inbox row goes back to any
    /// node instead, for inbox recovery to pick up. Forwarding to the transport left the row Incoming and owned by this
    /// live node, which no recovery touches before <see cref="DurabilitySettings.InboxStaleTime"/>, and a transport that
    /// requeues by publishing a copy ran the message twice.
    /// </summary>
    public async ValueTask DeferAsync(Envelope envelope)
    {
        var store = envelope.Store ?? _runtime.Storage;
        var incremented = false;
        try
        {
            // The recovered copy resumes from the persisted attempts, so a requeue policy still runs out
            await store.Inbox.IncrementIncomingEnvelopeAttemptsAsync(envelope);
            incremented = true;
            // GH-7151. Only if this node still owns it
            await store.ReleaseClaimedIncomingAsync(_runtime.DurabilitySettings.AssignedNodeNumber, [envelope]);
        }
        catch (Exception e)
        {
            // Not rethrown: the pipeline completes an envelope whose requeue throws, and that marks this row handled.
            // GH-6932. The listener releases it once the store answers again, which is the common case now that a
            // store outage pauses the listener and hands back what it had queued exactly when the store is away
            if (findListeningAgent() is { } agent)
            {
                agent.RememberUnreleased(envelope, store, incremented);
                _runtime.Logger.LogWarning(e,
                    "Could not release recovered envelope {EnvelopeId} ({MessageType}) back to any node. It is released once the message store answers again",
                    envelope.Id, envelope.MessageType);
            }
            else
            {
                _runtime.Logger.LogError(e,
                    "Error trying to release recovered envelope {EnvelopeId} ({MessageType}) back to any node. Its inbox row stays owned by this node until it is stale",
                    envelope.Id, envelope.MessageType);
            }
        }
    }

    private ListeningAgent? findListeningAgent()
    {
        var address = _inner?.Address;
        return address == null ? null : _runtime.Endpoints.FindListeningAgent(address) as ListeningAgent;
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask();
    }

    public Uri Address => _inner.Address;
    public ValueTask StopAsync()
    {
        return new ValueTask();
    }
}
