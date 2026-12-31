using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports.Sending;

namespace Wolverine.Transports.Local;

internal class DurableLocalQueue : ISendingAgent, IListenerCircuit, ILocalQueue, IPlaysScheduledMessages,
    IPausesForErrorPolicy
{
    private readonly IMessageInbox _inbox;
    private readonly ILogger _logger;
    private readonly IMessageTracker _messageLogger;
    private readonly WolverineRuntime _runtime;
    private readonly IMessageSerializer _serializer;
    private readonly DurabilitySettings _settings;

    // GH-4319. The local durable queue was the last per-message inbox INSERT that never batched: every
    // publish opened its own pooled connection for one row. Null when StoreIncomingBatchSize is 1.
    private readonly IEnvelopeStoreCoalescer? _storeCoalescer;
    private DurableReceiver? _receiver;
    private Restarter? _restarter;

    // F6. What reached this queue while it was paused -- a batch carrier assembled while its batch queue was paused,
    // above all -- held here until the queue resumes. Guarded by _receiverLock, together with the swap of _receiver,
    // the paused flags and _restarter, so a pause and a start each change all of them at once.
    private readonly object _receiverLock = new();
    private List<Envelope>? _heldWhilePaused;

    // GH-7102. On a global partition's companion queue, what the slot's listener delivered while this queue was paused or
    // being rebuilt, in the order it arrived. The slot listens on during such a pause. Guarded by _receiverLock
    private readonly LinkedList<(IListener Listener, Envelope Envelope)> _heldDeliveries = new();

    // GH-7102. True from the first held delivery until the last one was handed on, so that what arrives meanwhile lines up
    // behind them. Written under _receiverLock
    private volatile bool _holdsDeliveries;

    // GH-7102. Set by a drain and cleared by the next start: this node is stopping, or has given its slot up, so nothing is
    // held any more and no pause may bring the queue back by itself. Written under _receiverLock
    private volatile bool _drained;

    // GH-7102. The receiver that a pause or a fault took away last. It hands back the rows of deliveries that never ran
    private DurableReceiver? _takenAway;

    // Serializes StartAsync against itself. Only StartAsync takes it, so a pause raised from a handler still running
    // in the drain a start is waiting for can never wait on it.
    private readonly SemaphoreSlim _startLock = new(1, 1);

    // L1. The drain of the receiver a pause took away, when that pause did not wait for it. The restart waits for it
    // so the old receiver's release can never hand back rows the new receiver has already taken.
    private Task? _pausedDrain;

    // GH-5586. Set once the queue holds InMemoryLimit envelopes, and cleared once it has drained to its
    // BufferingLimits.Restart. While it is set, what is published here is written to the inbox for any node and left
    // there for recovery, instead of the publisher waiting for room.
    private volatile bool _full;

    // GH-5586. Leaving a message in the inbox only works when something will recover it from there: a real message
    // store and a durability agent. Without them the queue takes everything published to it, as before 7.0, but
    // without ever making the publisher wait for room.
    private readonly bool _canLeaveInInbox;

    /// <summary>
    /// GH-5586. How many envelopes a durable local queue holds in memory before what is published to it waits in the
    /// inbox instead. The same number its in-memory block was bounded at before 7.0, so a queue that never filled that
    /// far behaves exactly as it did.
    /// </summary>
    internal const int InMemoryLimit = Block<Envelope>.DefaultBoundedCapacity;

    public DurableLocalQueue(Endpoint endpoint, WolverineRuntime runtime)
    {
        Uri = endpoint.Uri;
        _settings = runtime.DurabilitySettings;

        // When ancillary stores exist, wrap the inbox so that envelopes whose
        // Store property has already been stamped (by ApplyAncillaryStoreFrame
        // during handler execution) are persisted in the correct database.
        // Without this, all local-queue messages land in the main store's inbox
        // regardless of the handler's ancillary store association.
        _inbox = runtime.Stores != null && runtime.Stores.HasAnyAncillaryStores()
            ? new DelegatingMessageInbox(runtime.Storage.Inbox, runtime.Stores)
            : runtime.Storage.Inbox;

        _messageLogger = runtime.MessageTrackingFor(endpoint);
        _serializer = endpoint.DefaultSerializer ??
                      throw new ArgumentOutOfRangeException(nameof(endpoint),
                          "No default serializer for this Endpoint");
        Destination = endpoint.Uri;

        _runtime = runtime;

        Endpoint = endpoint;
        ReplyUri = TransportConstants.RepliesUri;

        _logger = runtime.LoggerFactory.CreateLogger<DurableLocalQueue>();
        ErrorPolicyPause = new ErrorPolicyPause(runtime, endpoint, _logger);

        if (endpoint.CircuitBreakerOptions != null)
        {
            CircuitBreaker = new CircuitBreaker(endpoint.CircuitBreakerOptions, this, runtime.Observer,
                runtime.DurabilitySettings.Clock);
            Pipeline = new HandlerPipeline(runtime, new CircuitBreakerTrackedExecutorFactory(CircuitBreaker, runtime),
                endpoint)
            {
                TelemetryEnabled = endpoint.TelemetryEnabled
            };
        }
        else
        {
            Pipeline = new HandlerPipeline(runtime, runtime, endpoint);
        }

        _receiver = new DurableReceiver(endpoint, runtime, Pipeline, Block<Envelope>.Unbounded);

        _canLeaveInInbox = runtime.Storage is not NullMessageStore
                           && _settings.DurabilityAgentEnabled
                           && _settings.Mode is DurabilityMode.Solo or DurabilityMode.Balanced;

        if (_settings.StoreIncomingBatchSize > 1)
        {
            // GH-5171. One lane per database when the inbox fans out to several
            _storeCoalescer = EnvelopeStoreCoalescing.Build(EnvelopeStoreCoalescing.PartitionerFor(_inbox),
                envelopes => _inbox.StoreIncomingAsync(envelopes),
                envelope => _inbox.StoreIncomingAsync(envelope),
                _settings.StoreIncomingBatchSize, Uri, _logger);
        }
    }

    public CircuitBreaker? CircuitBreaker { get; }

    /// <summary>GH-5945. An error policy pause waiting to be reported as resumed.</summary>
    internal ErrorPolicyPause ErrorPolicyPause { get; }

    /// <summary>
    /// Immediately latch the receiver to stop processing new messages.
    /// </summary>
    public void LatchReceiver()
    {
        Latched = true;
        _receiver?.Latch();
    }

    int IListenerCircuit.QueueCount => queueCount;

    // GH-7102. The held deliveries count, or a slot reading a database queue would never see back pressure during a pause
    private int queueCount => (_receiver?.QueueCount ?? 0) + _heldDeliveries.Count;

    async Task IListenerCircuit.EnqueueDirectlyAsync(IEnumerable<Envelope> envelopes)
    {
        // F17. Every caller of this has already claimed these rows for this node -- the scheduled poller, inbox
        // recovery -- and the only thing that can give them back is that caller, on an exception (GH-3680, GH-4822).
        // Returning quietly from a paused queue left them Incoming and owned by a live node, which nothing reclaims.
        // Same answer ListeningAgent gives when it has no receiver.
        var receiver = _receiver ?? throw new InvalidOperationException(
            $"The durable local queue at {Uri} is paused and cannot accept recovered or scheduled messages until it resumes");

        foreach (var envelope in envelopes) await receiver.EnqueueAsync(envelope);
    }

    public ValueTask PauseAsync(TimeSpan pauseTime)
    {
        // L1. Usually raised from inside this queue's own handler pipeline (AndPauseProcessing, PauseThenRequeue),
        // so it must not wait for the queue to drain: the frame that asked for the pause is part of what the drain
        // waits for, and it sat out the whole DrainTimeout waiting on itself. The drain still latches first and
        // still waits for running handlers before it releases their rows (GH-4797) -- it just does so in the
        // background, where the frame that asked for it can finish.

        // GH-5446. Not the breaker's pause, so the start that ends it is not a breaker recovery
        CircuitBreaker?.PauseSuperseded();

        // GH-5945. Nor is it an error policy's resume
        ErrorPolicyPause.Superseded();

        return pauseCoreAsync(pauseTime, waitForDrain: false);
    }

    /// <summary>
    /// GH-5945. <see cref="PauseAsync" /> for an error policy's (or a rate limit's) pause, reported to
    /// <c>IWolverineObserver.ListenerPaused</c> now and to <c>ListenerResumed</c> once the queue accepts again.
    /// </summary>
    async ValueTask IPausesForErrorPolicy.PauseForErrorPolicyAsync(TimeSpan pauseTime, Exception? exception)
    {
        CircuitBreaker?.PauseSuperseded();
        await ErrorPolicyPause.PausingAsync(pauseTime, exception);
        await pauseCoreAsync(pauseTime, waitForDrain: false);
    }

    public ValueTask PauseWithDrainAsync(TimeSpan pauseTime)
    {
        // The circuit breaker's pause replaces any error policy pause, and reports its own end (GH-5446)
        ErrorPolicyPause.Superseded();

        // Only ever called from outside the pipeline (the circuit breaker), so waiting here is safe.
        return pauseCoreAsync(pauseTime, waitForDrain: true);
    }

    private async ValueTask pauseCoreAsync(TimeSpan pauseTime, bool waitForDrain)
    {
        DurableReceiver? receiver;
        lock (_receiverLock)
        {
            Latched = true;
            // GH-3832 — remember that this latch is a timed pause so Status reports Paused rather than
            // the TooBusy that a back-pressure latch reports. This one is released by the Restarter
            // installed at the end of this method; TooBusy is released by the queue draining.
            _paused = true;

            receiver = _receiver;
            _receiver = null;
            _takenAway = receiver ?? _takenAway;
        }

        if (receiver != null)
        {
            // Latched BEFORE the drain, which is what makes DurableReceiver.DrainAsync wait for the handlers still
            // running before it releases their rows
            receiver.Latch();

            var drain = drainPausedReceiverAsync(receiver);
            if (waitForDrain)
            {
                await drain;
            }
            else
            {
                _pausedDrain = drain;
            }
        }

        CircuitBreaker?.Reset();

        lock (_receiverLock)
        {
            // A start since this pause took the receiver has resumed the queue, so this pause no longer applies. Nor does it
            // after a drain (GH-7102): only an explicit start ends that
            if (!_paused || _drained) return;

            // A second pause while paused -- a sibling handler failing the same way -- restarts the clock instead of
            // leaving two restarters behind. Installed before Paused is published: a subscriber that resumes the
            // queue on that event has to find this Restarter to dispose, or it fires later on an accepting queue.
            _restarter?.Dispose();
            _restarter = new Restarter(() => startAsync(CircuitBreakerResetReason.PauseTimeElapsed), pauseTime,
                () => _paused && !_drained, Uri, _logger, _runtime.Stopping);

            _runtime.Tracker.Publish(
                new ListenerState(Endpoint.Uri, Endpoint.EndpointName, ListeningStatus.Paused));
        }

        _logger.LogInformation("Pausing message listening at {Uri}", Endpoint.Uri);
    }

    private Task drainPausedReceiverAsync(DurableReceiver receiver)
    {
        // Task.Run, so nothing of the drain runs on the caller's frame, which may be a handler of this very queue
        return Task.Run(async () =>
        {
            try
            {
                await receiver.DrainAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to drain in flight messages for {Uri}", Destination);
            }
        });
    }

    private Uri? _partitionSlotUri;

    /// <summary>
    /// When this queue is a global partition's companion local queue, the slot's external address. The slot's
    /// <c>ListeningAgent</c> stamps it when it installs the bridge, and every receiver this queue builds --
    /// the one from the constructor and every rebuild in <see cref="StartAsync"/> after a slot handoff -- carries
    /// it as <see cref="DurableReceiver.AlsoReleaseIncomingAt"/>, so losing the slot releases the rows that
    /// arrived through the shard queue table and not only the ones that took the local shortcut.
    /// </summary>
    internal Uri? PartitionSlotUri
    {
        get => _partitionSlotUri;
        set
        {
            _partitionSlotUri = value;
            if (_receiver != null)
            {
                _receiver.AlsoReleaseIncomingAt = value;
            }
        }
    }

    private IReadOnlyList<Uri> _listenOnlySlotUris = [];

    /// <summary>
    /// GH-6502. The addresses of the listen-only slots (GH-6499) that bridge into this companion queue beside
    /// <see cref="PartitionSlotUri"/>. A row that arrived through one of them is written at its address, so a drain
    /// releases them too
    /// </summary>
    internal IReadOnlyList<Uri> ListenOnlySlotUris => _listenOnlySlotUris;

    /// <summary>
    /// GH-6502. Set the slot addresses this companion queue releases on a drain: always the publish target's slot,
    /// plus every listen-only slot with the same index. Each slot's listener sets the same values, so the order they
    /// start in makes no difference
    /// </summary>
    internal void SetPartitionSlots(Uri publishTargetSlot, IReadOnlyList<Uri> listenOnlySlots)
    {
        _listenOnlySlotUris = listenOnlySlots;
        if (_receiver != null)
        {
            _receiver.AlsoReleaseIncomingAtListenOnlySlots = listenOnlySlots;
        }

        PartitionSlotUri = publishTargetSlot;
    }

    public ValueTask StartAsync()
    {
        return startAsync(CircuitBreakerResetReason.ExplicitStart);
    }

    private async ValueTask startAsync(CircuitBreakerResetReason reason)
    {
        if (((IListenerCircuit)this).Status == ListeningStatus.Accepting)
        {
            return;
        }

        // Reached from the pause's Restarter, from a global partition slot coming back, and from anything that
        // resumes the queue on its Paused event, so two starts can overlap. Unserialized, each built a receiver and
        // the later one replaced the earlier, which was never disposed. Same re-check under the lock as
        // ListeningAgent.StartAsync (GH-5217).
        await _startLock.WaitAsync();
        try
        {
            if (((IListenerCircuit)this).Status == ListeningStatus.Accepting)
            {
                return;
            }

            await startQueueAsync(resumingFromPause: reason != CircuitBreakerResetReason.ExplicitStart);
        }
        finally
        {
            _startLock.Release();
        }

        // GH-5446. Outside the start lock, so an observer that reaches back into this queue cannot deadlock it
        if (((IListenerCircuit)this).Status == ListeningStatus.Accepting)
        {
            if (CircuitBreaker != null)
            {
                await CircuitBreaker.ListenerResumedAsync(reason, _logger);
            }

            // GH-5945. Same rule for an error policy's pause
            await ErrorPolicyPause.ResumedAsync();
        }
    }

    /// <param name="resumingFromPause">GH-7156. True for the end of a pause and for a rebuild, which a drain since then
    /// overrules: only an explicit start brings back a queue that was drained</param>
    private async ValueTask startQueueAsync(bool resumingFromPause = false)
    {
        // L1. A pause that did not wait for its drain leaves it here. The drain ends in a release of every row this
        // node owns at this address, so it has to be over before a new receiver starts taking rows at the same one.
        // It cannot throw, and once the handlers running at pause time finish it is quick.
        var pausedDrain = Interlocked.Exchange(ref _pausedDrain, null);
        if (pausedDrain != null)
        {
#pragma warning disable VSTHRD003 // started by the pause, and awaiting it is the whole point
            await pausedDrain;
#pragma warning restore VSTHRD003
        }

        var receiver = new DurableReceiver(Endpoint, _runtime, Pipeline, Block<Envelope>.Unbounded)
        {
            AlsoReleaseIncomingAt = _partitionSlotUri,
            AlsoReleaseIncomingAtListenOnlySlots = _listenOnlySlotUris
        };

        // Counts as working at this address before the queue can claim a row for it, and waits out a blanket release
        // by the paused receiver that is still in flight, so that release cannot catch a row claimed for this one
        await receiver.ActivateAsync();

        List<Envelope>? held;
        var drainedMeanwhile = false;
        lock (_receiverLock)
        {
            // GH-7156. The node gave up its slot while this restart was under way, past the checks before it. The drain did
            // not see this receiver, so it never runs anything
            drainedMeanwhile = resumingFromPause && _drained;
            if (!drainedMeanwhile) _receiver = receiver;
        }

        if (drainedMeanwhile)
        {
            _logger.LogInformation("The pause of {Uri} ended after the queue was drained, so it does not start again", Uri);
            receiver.Latch();
            await receiver.DrainAsync();
            await receiver.DisposeAsync();
            return;
        }

        lock (_receiverLock)
        {
            held = _heldWhilePaused;
            _heldWhilePaused = null;

            Latched = false;
            _paused = false;
            _drained = false;
            _restarter?.Dispose();
            _restarter = null;

            _runtime.Tracker.Publish(new ListenerState(receiver.Uri, Endpoint.EndpointName,
                ListeningStatus.Accepting));
        }

        if (held != null)
        {
            foreach (var envelope in held) await receiver.EnqueueAsync(envelope);
        }

        await receiveHeldDeliveriesAsync(receiver);
    }

    /// <summary>
    /// F6. Hold an envelope that reached this queue while it was paused, or answer the receiver to hand it to.
    /// </summary>
    private DurableReceiver? receiverOrHold(Envelope envelope)
    {
        var receiver = _receiver;
        if (receiver is { HasFaulted: false }) return receiver;

        lock (_receiverLock)
        {
            if (_receiver is { HasFaulted: true } faulted && !Latched)
            {
                replaceFaultedReceiver(faulted);
            }

            if (_receiver != null) return _receiver;

            (_heldWhilePaused ??= []).Add(envelope);
            return null;
        }
    }

    /// <summary>
    /// GH-5358. No ListeningAgent owns a local queue, so nothing else would ever replace a receiver whose block faulted
    /// terminally (jasperfx#506), and every message sent here afterwards would throw for the life of the process. Taken
    /// out the way a pause takes a receiver out: latched, so what is published meanwhile is stored for recovery rather
    /// than held against rows the drain is about to release, and drained, which hands the faulted receiver's rows back
    /// for recovery to run again. The rows are durable, so unlike a buffered queue nothing is lost. Called under
    /// <see cref="_receiverLock" />.
    /// </summary>
    private void replaceFaultedReceiver(DurableReceiver faulted)
    {
        _receiver = null;
        _takenAway = faulted;
        Latched = true;

        _logger.LogWarning(
            "The durable local queue at {Uri} faulted and is being rebuilt. Its {Count} envelope(s) still owned by this node are being released for recovery",
            Uri, faulted.QueueCount);

        faulted.Latch();

        // startAsync waits for this before the new receiver can claim a row at the same address (L1). Disposed
        // asynchronously, as ListeningAgent disposes a faulted receiver: the sync Dispose skips DisposeAsync's work.
        _pausedDrain = Task.Run(async () =>
        {
            try
            {
                await faulted.DrainAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to drain in flight messages for {Uri}", Destination);
            }

            try
            {
                await faulted.DisposeAsync();
            }
            catch (Exception e)
            {
                _logger.LogInformation(e, "Error disposing the faulted receiver for {Uri}", Uri);
            }
        });

        _ = Task.Run(async () =>
        {
            await _startLock.WaitAsync();
            try
            {
                // A pause since then owns the restart, through its Restarter
                if (_receiver == null && !_paused && !_drained) await startQueueAsync(resumingFromPause: true);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Unable to rebuild the faulted durable local queue at {Uri}", Uri);
            }
            finally
            {
                _startLock.Release();
            }
        });
    }

    private bool _paused;

    // GH-3832 — a timed pause must not read as the back-pressure TooBusy latch;
    // LatchReceiver() (agent-restriction latch) deliberately keeps the TooBusy mapping for now.
    ListeningStatus IListenerCircuit.Status => _paused
        ? ListeningStatus.Paused
        : Latched ? ListeningStatus.TooBusy : ListeningStatus.Accepting;

    public Uri Uri { get; }

    public IHandlerPipeline Pipeline { get; }

    public void Dispose()
    {
        _receiver?.SafeDispose();
        CircuitBreaker?.SafeDisposeSynchronously();

        // A pending Restarter would otherwise start the queue again after its host has gone
        lock (_receiverLock)
        {
            _restarter?.SafeDispose();
            _restarter = null;
        }
    }

    async ValueTask IReceiver.ReceivedAsync(IListener listener, Envelope[] messages)
    {
        foreach (var envelope in messages) await receiveAsync(listener, envelope);
    }

    ValueTask IReceiver.ReceivedAsync(IListener listener, Envelope envelope)
    {
        return receiveAsync(listener, envelope);
    }

    /// <summary>
    /// GH-7102. A delivery from the listener of a global partition slot, which this queue is the companion of. An error
    /// policy or the circuit breaker can pause this queue alone, when the message that failed took the local shortcut, and
    /// the slot's listener receives on. There is no receiver during the pause, so every delivery used to throw: a broker got
    /// it back and delivered it again at once, for the whole pause, and a database queue's message, which is in the inbox
    /// by then, was left there owned by this node and never ran.
    /// </summary>
    private async ValueTask receiveAsync(IListener listener, Envelope envelope)
    {
        while (true)
        {
            var receiver = receiverOrHold(listener, envelope, out var givenUp);
            if (givenUp)
            {
                await handBackAsync(listener, envelope);
                return;
            }

            // Held, or received. Otherwise a pause latched the receiver in between, so look again
            if (receiver == null || await receiver.TryReceiveAsync(listener, envelope)) return;
        }
    }

    private DurableReceiver? receiverOrHold(IListener listener, Envelope envelope, out bool givenUp)
    {
        givenUp = false;

        var receiver = _receiver;
        if (receiver is { HasFaulted: false } && !Latched && !_holdsDeliveries && !_drained) return receiver;

        lock (_receiverLock)
        {
            givenUp = isGivenUp();
            if (givenUp) return null;

            // Nothing else notices it: the slot's listener only sees the bridge in front of this queue
            if (_receiver is { HasFaulted: true } faulted) replaceFaultedReceiver(faulted);

            if (_receiver != null && !_holdsDeliveries) return _receiver;

            // The drain of the pause releases every row this node owns at the slot's address, and the slot's own recovery
            // may then bring a message that is already held
            if (!envelope.WasPersistedInInbox || _heldDeliveries.All(x => x.Envelope.Id != envelope.Id))
            {
                _heldDeliveries.AddLast((listener, envelope));
            }

            _holdsDeliveries = true;
            return null;
        }
    }

    // A pause and a rebuild take the receiver out as they latch. Latched with its receiver in place, the queue is being stopped
    private bool isGivenUp() => _drained || (Latched && _receiver != null);

    private async Task receiveHeldDeliveriesAsync(DurableReceiver receiver)
    {
        while (true)
        {
            (IListener Listener, Envelope Envelope) next;
            lock (_receiverLock)
            {
                // Paused again, and the next start goes on from here. Or drained, which handed the rest back
                if (!ReferenceEquals(_receiver, receiver)) return;

                if (_heldDeliveries.First == null)
                {
                    _holdsDeliveries = false;
                    return;
                }

                next = _heldDeliveries.First.Value;
                _heldDeliveries.RemoveFirst();
            }

            try
            {
                if (await receiver.TryReceiveAsync(next.Listener, next.Envelope)) continue;
            }
            catch (Exception e)
            {
                // The rest still has to be received, or nothing that arrives from now on ever is
                _logger.LogError(e, "Error receiving message {MessageId}, which was held while {Uri} was paused",
                    next.Envelope.Id, Uri);
                await handBackAsync(next.Listener, next.Envelope, listenerIsClosing: false);
                continue;
            }

            bool givenUp;
            lock (_receiverLock)
            {
                givenUp = isGivenUp();
                if (!givenUp)
                {
                    _heldDeliveries.AddFirst(next);
                    _holdsDeliveries = true;
                }
            }

            if (givenUp) await handBackAsync(next.Listener, next.Envelope);
        }
    }

    /// <summary>
    /// GH-7102. A delivery that will not run on this node, which is stopping or has given the slot up. A message that is in
    /// the inbox goes to whichever node recovers it. Any other goes back to the broker: with the listener as it closes where
    /// the transport supports that, which keeps its place in the queue, and deferred everywhere else.
    /// </summary>
    private async ValueTask handBackAsync(IListener listener, Envelope envelope, bool listenerIsClosing = true)
    {
        try
        {
            if (envelope.WasPersistedInInbox)
            {
                envelope.Destination ??= listener.Address;
                (_receiver ?? _takenAway)?.HandBackRow(envelope);
            }
            else if (!listenerIsClosing || listener is not ISupportDelayedRequeue)
            {
                await listener.DeferAsync(envelope);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error handing back message {MessageId} from {Listener}", envelope.Id, listener.Address);
        }
    }

    async ValueTask IReceiver.DrainAsync()
    {
        DurableReceiver? receiver;
        (IListener Listener, Envelope Envelope)[] held;
        lock (_receiverLock)
        {
            // GH-7102. The end of a pause must not start this queue again on a node that has given up its slot
            _drained = true;
            _restarter?.Dispose();
            _restarter = null;

            receiver = _receiver;
            held = _heldDeliveries.ToArray();
            _heldDeliveries.Clear();
            _holdsDeliveries = false;
        }

        receiver?.Latch();

        // GH-7156. A pause took the receiver away and did not wait for its drain. A handler that was running before the pause
        // may still be running, and the node is giving up its slot: wait for it, as a drain of the receiver itself would
        var pausedDrain = receiver == null ? Volatile.Read(ref _pausedDrain) : null;
        if (pausedDrain != null)
        {
#pragma warning disable VSTHRD003 // started by the pause, and waiting for it is the point
            await pausedDrain;
#pragma warning restore VSTHRD003
        }

        foreach (var (listener, envelope) in held) await handBackAsync(listener, envelope);

        // GH-4662 removed the store-and-enqueue RetryBlock -- the write is awaited by its caller now --
        // so the coalescer is the only thing left here that can hold a started flush.
        if (_storeCoalescer != null)
        {
            await _storeCoalescer.DrainAsync();
        }

        if (receiver != null)
            await drainOnceAsync(receiver);
    }

    // GH-7137. The listener of a global partition slot drains this queue when it stops, and a shutdown then drains every
    // local queue. A receiver whose handler outlasted the drain timeout is not waited for a second time. A queue that was
    // started again since has a new receiver
    private DurableReceiver? _drainedReceiver;
    private TaskCompletionSource _drain = new();

    private async Task drainOnceAsync(DurableReceiver receiver)
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? running = null;
        lock (_receiverLock)
        {
            if (_drainedReceiver == receiver)
            {
                running = _drain.Task;
            }
            else
            {
                _drainedReceiver = receiver;
                _drain = drain;
            }
        }

        if (running != null)
        {
#pragma warning disable VSTHRD003 // the same drain, started by the other caller
            await running;
#pragma warning restore VSTHRD003
            return;
        }

        try
        {
            await receiver.DrainAsync();
        }
        finally
        {
            drain.TrySetResult();
        }
    }

    // F6. While paused there is no receiver. What is enqueued meanwhile -- a batch carrier above all, whose members'
    // rows depend on it reaching a terminal -- is held and runs when the queue resumes, rather than thrown away
    // (Enqueue) or thrown at a caller with no way to give it back (EnqueueAsync, the batching processor).
    void ILocalReceiver.Enqueue(Envelope envelope)
    {
        receiverOrHold(envelope)?.Enqueue(envelope);
    }

    ValueTask ILocalReceiver.EnqueueAsync(Envelope envelope)
    {
        var receiver = receiverOrHold(envelope);
        return receiver == null ? ValueTask.CompletedTask : receiver.EnqueueAsync(envelope);
    }

    int IHasQueueDepth.QueueCount => queueCount;

    public Uri Destination { get; }

    public Endpoint Endpoint { get; }

    public Uri? ReplyUri { get; set; }

    public bool Latched { get; private set; }

    public bool IsDurable => true;

    /// <summary>
    /// GH-5586. Is the queue holding all it should in memory? Once it is, it stays full until it has drained to its
    /// BufferingLimits.Restart, so a publisher's messages do not flip between the queue and the inbox one by one.
    /// </summary>
    internal bool IsFull
    {
        get
        {
            if (!_canLeaveInInbox) return false;

            var count = _receiver?.QueueCount ?? 0;
            if (_full)
            {
                if (count <= Math.Min(Endpoint.BufferingLimits.Restart, InMemoryLimit / 2)) _full = false;
            }
            else if (count >= InMemoryLimit)
            {
                _full = true;
            }

            return _full;
        }
    }

    /// <summary>
    /// GH-5699. An envelope sent to this queue by its address -- <c>EndpointFor(...).SendAsync()</c>, or a
    /// <see cref="Fault{T}" /> going to the reply address a saga asked for -- never went through the local message route
    /// that marks a local envelope <see cref="EnvelopeStatus.Incoming" />. Written to the inbox as it is, its row would
    /// stay <see cref="EnvelopeStatus.Outgoing" /> with no owner, and recovery would never pick it up after a crash.
    /// </summary>
    internal void PrepareForInbox(Envelope envelope)
    {
        if (envelope.Status != EnvelopeStatus.Outgoing) return;

        envelope.PrepareForIncomingPersistence(_settings.Clock.GetUtcNow(), _settings);
    }

    /// <summary>
    /// GH-5586. Called as an envelope bound here joins a transaction. If the queue is full (or latched), its inbox row
    /// is written for any node and the flush after the commit leaves it for recovery, so the publisher never waits for
    /// room in the queue.
    /// </summary>
    internal void ChooseInboxOwner(Envelope envelope)
    {
        if (envelope.Status != EnvelopeStatus.Incoming) return;

        if (Latched || IsFull)
        {
            envelope.OwnerId = TransportConstants.AnyNode;
            envelope.LeftInInboxForRecovery = true;
        }
    }

    public async ValueTask EnqueueOutgoingAsync(Envelope envelope)
    {
        // The envelope would be persisted regardless
        if (Latched)
        {
            return;
        }

        _messageLogger.Sent(envelope);

        // GH-5586. Its row was written for any node because the queue was full when it joined the transaction, so
        // recovery brings it into the queue once there is room
        if (envelope.LeftInInboxForRecovery)
        {
            return;
        }

        // A pause can land between the check above and here
        var receiver = receiverOrHold(envelope);
        if (receiver != null) await receiver.EnqueueAsync(envelope);
    }

    public ValueTask StoreAndForwardAsync(Envelope envelope)
    {
        // Try this first, let everything fail if it fails, don't want to log
        writeMessageData(envelope);

        _messageLogger.Sent(envelope);

        envelope.PrepareForIncomingPersistence(_settings.Clock.GetUtcNow(), _settings);

        if (Latched)
        {
            envelope.OwnerId = TransportConstants.AnyNode;
        }

        // GH-4662: awaited rather than posted to a RetryBlock, so a store that stays down fails the
        // publish instead of discarding the envelope behind the caller's back.
        return new ValueTask(storeAndEnqueueAsync(envelope));
    }

    /// <inheritdoc />
    public Task PlayNowAsync(Envelope envelope)
    {
        writeMessageData(envelope);
        _messageLogger.Sent(envelope);
        envelope.PrepareForIncomingPersistence(_settings.Clock.GetUtcNow(), _settings);

        var receiver = _receiver ?? throw new InvalidOperationException(
            $"The durable local queue {Uri} is paused, so it cannot play {envelope.MessageType}");

        return receiver.Pipeline.InvokeAsync(envelope, receiver);
    }

    public bool SupportsNativeScheduledSend => true;

    // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
    public DateTimeOffset LastMessageSentAt => DateTimeOffset.UtcNow;

    /// <summary>
    /// If the handler for this message type targets an ancillary store on a
    /// different database, set envelope.Store so that the DelegatingMessageInbox
    /// persists it in the correct store for transactional atomicity. The
    /// receiving handler's store association wins over the publishing context's
    /// store: a message published from a main-store handler can be persisted
    /// transactionally by an ancillary-store handler. Without overriding here,
    /// a publisher-stamped envelope.Store (the main store) would carry through
    /// the inbox and cause FlushOutgoingMessagesOnCommit to point at the
    /// publisher's inbox table while the receiving Marten/Polecat session was
    /// connected to the ancillary database. See GH-2669.
    /// </summary>
    internal void AssignAncillaryStoreIfNeeded(Envelope envelope)
    {
        if (_runtime.Stores == null) return;

        // Uri, not just the message type: a sticky handler makes the owning store endpoint specific,
        // and a local queue only ever feeds the handler chain for its own endpoint (GH-3886).
        var store = _runtime.Stores.TryFindAncillaryStoreForMessageType(Uri, envelope.MessageType);
        if (store != null)
        {
            envelope.Store = store;
        }
    }

    private async Task storeAndEnqueueAsync(Envelope envelope)
    {
        // GH-5586. A full queue is treated like a latched one: the row is written for any node and left for
        // recovery, rather than the publisher waiting for room once it is written
        var leaveForRecovery = Latched || IsFull;

        try
        {
            // Use AnyNode when latched or full so the durability agent can recover the message.
            envelope.OwnerId = leaveForRecovery
                ? TransportConstants.AnyNode
                : _settings.AssignedNodeNumber;

            // The ancillary store has to be stamped BEFORE the envelope joins a batch: both
            // DelegatingMessageInbox and MultiTenantedMessageStore group the batched overload by
            // Store/TenantId, and they can only group on what is already on the envelope.
            AssignAncillaryStoreIfNeeded(envelope);

            // GH-4662: retried inline, and on exhaustion the exception reaches whoever called
            // PublishAsync/ScheduleAsync. Before this it was swallowed by a RetryBlock that had
            // already handed the caller a completed task, so a store outage lost the message with
            // nothing but an Information line to show for it.
            await DurableWriteRetry.ExecuteAsync(
                () => _storeCoalescer != null
                    ? _storeCoalescer.StoreAsync(envelope)
                    : _inbox.StoreIncomingAsync(envelope),
                envelope, _logger, _runtime.Cancellation);

            envelope.WasPersistedInInbox = true;
        }
        catch (DuplicateIncomingEnvelopeException e)
        {
            _logger.LogError(e, "Duplicate incoming envelope detected");
            return;
        }

        if (leaveForRecovery)
        {
            return;
        }

        if (envelope.Status == EnvelopeStatus.Incoming)
        {
            // The row was written owned by this node, so a pause that landed during the write must not lose it:
            // held, it runs when the queue resumes
            var receiver = receiverOrHold(envelope);
            if (receiver != null) await receiver.EnqueueAsync(envelope);
        }
    }

    private void writeMessageData(Envelope envelope)
    {
        if (envelope.Message is null)
        {
            throw new ArgumentOutOfRangeException(nameof(envelope), "Envelope.Message is null");
        }

        if (envelope.Data == null || envelope.Data.Length == 0)
        {
            _serializer.Write(envelope);
            envelope.ContentType = _serializer.ContentType;
        }
    }
}