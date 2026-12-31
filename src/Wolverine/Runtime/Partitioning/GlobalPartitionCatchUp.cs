using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
///     GH-7020. A listener of a global partition slot that can say when it read the slot's queue, so the node that has
///     just taken the slot knows when it has read everything that was waiting there. The PostgreSQL and SQL Server
///     database queue listeners report their reads; a listener that does not (the brokers) gets no catch-up, and its
///     node takes the local shortcut as soon as it listens, as before
/// </summary>
internal interface IReportGlobalPartitionReads
{
    GlobalPartitionCatchUp? CatchUp { get; set; }

    /// <summary>
    ///     Whether the slot's queue holds no message ready to read right now. Asked as the slot's listener starts, so a
    ///     node that finds nothing waiting is caught up before it accepts anything
    /// </summary>
    Task<bool> QueueIsEmptyAsync(CancellationToken token);

    /// <summary>
    ///     GH-7126. Read the slot's queue again now rather than after the polling interval. Asked as the catch-up begins,
    ///     because a read that finished before it doesn't count
    /// </summary>
    void ReadAgain();
}

/// <summary>
///     GH-7020. The catch-up of one global partition slot on the node that has just taken it. Until it has caught up,
///     <see cref="GlobalPartitionedRoute" /> keeps sending the slot's messages through the slot's queue, as a node that
///     does not own the slot does, instead of handing them straight to the companion local queue. Otherwise a message
///     sent now would run ahead of the messages of its group still waiting in the queue or in the old owner's hand-back.
///     <para>
///         Caught up takes both of these, in either order:
///     </para>
///     <list type="number">
///         <item>
///             Each inbox recovery loop of the slot (its own address, and the companion queue's) has finished a pass that
///             found nothing: the messages the old owner handed back are in the companion queue, ahead of anything sent
///             after.
///         </item>
///         <item>
///             A read of the slot's queue that started after this node's last write to the queue came back empty, while
///             no message this node routed through the queue is still on its way there: not yet written by the slot's
///             sending agent, or still in an open transaction's outbox.
///         </item>
///     </list>
///     Once caught up, the route reads one volatile flag per message. The lock below is only taken while catching up.
/// </summary>
internal sealed class GlobalPartitionCatchUp
{
    /// <summary>
    ///     A message routed through the slot's queue while catching up that is never written (its transaction rolled
    ///     back, or a preview built it and threw it away) stops holding the catch-up back after this long
    /// </summary>
    internal TimeSpan UnwrittenSendTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     How soon the slot's listener reads the queue again after a read that took messages, while catching up
    /// </summary>
    internal static readonly TimeSpan ReadAgainAfter = TimeSpan.FromMilliseconds(50);

    // One counter for every slot of the process: only the order of a write and the start of a read matters
    private static long _clock;

    // IMessageBus.PreviewSubscriptions routes a message it never sends. While a slot catches up, such an envelope must
    // not hold the switch to the shortcut back
    [ThreadStatic] private static bool _previewing;

    /// <summary>
    ///     Marks the routing on this thread as a preview of where a message would go, until disposed
    /// </summary>
    internal static PreviewScope Previewing()
    {
        var previous = _previewing;
        _previewing = true;
        return new PreviewScope(previous);
    }

    internal readonly struct PreviewScope : IDisposable
    {
        private readonly bool _previous;

        public PreviewScope(bool previous) => _previous = previous;

        public void Dispose() => _previewing = _previous;
    }

    private readonly Endpoint _slot;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    // Envelope id -> when it was routed through the queue, for the messages routed while catching up
    private readonly Dictionary<Guid, long> _routedThroughQueue = new();

    private volatile bool _caughtUp = true;
    private bool _recoveryOfSlotIsClean = true;
    private bool _recoveryOfCompanionIsClean = true;
    private long _lastWrite;
    private long _lastEmptyReadStarted = -1;
    private long _started;

    public GlobalPartitionCatchUp(Endpoint slot, IWolverineRuntime runtime)
    {
        _slot = slot;
        _runtime = runtime;
        _logger = runtime.LoggerFactory.CreateLogger<GlobalPartitionCatchUp>();
    }

    /// <summary>
    ///     Whether the node may take the local shortcut for this slot. False from <see cref="Begin" /> until it has
    ///     caught up
    /// </summary>
    public bool IsCaughtUp => _caughtUp;

    /// <summary>
    ///     The slot's listener starts on this node (it took the slot, or resumed it). Called before the listener says it
    ///     is accepting, so the route never sees an accepting listener with the last ownership's caught-up flag
    /// </summary>
    /// <param name="recoversSlot">Whether an inbox recovery loop runs for the slot's own address</param>
    /// <param name="recoversCompanion">Whether an inbox recovery loop runs for the companion queue</param>
    public void Begin(bool recoversSlot, bool recoversCompanion)
    {
        lock (_gate)
        {
            _caughtUp = false;
            _recoveryOfSlotIsClean = !recoversSlot;
            _recoveryOfCompanionIsClean = !recoversCompanion;
            _lastEmptyReadStarted = -1;
            _routedThroughQueue.Clear();
            _started = Stopwatch.GetTimestamp();
        }

        _logger.LogDebug(
            "Catching up with global partition slot {Slot}: its messages go through its queue until everything waiting there has been read",
            _slot.Uri);
    }

    /// <summary>
    ///     The route sends a message through the slot's queue. Answers false when the slot has caught up meanwhile, and
    ///     the message may take the shortcut after all. Taken together with the completion under one lock, so no message
    ///     routed through the queue can be left behind by the switch to the shortcut
    /// </summary>
    public bool TryRouteThroughQueue(Func<Envelope> createThroughQueue, out Envelope envelope)
    {
        lock (_gate)
        {
            if (_caughtUp)
            {
                envelope = null!;
                return false;
            }

            envelope = createThroughQueue();
            if (!_previewing) _routedThroughQueue[envelope.Id] = Stopwatch.GetTimestamp();
            return true;
        }
    }

    /// <summary>
    ///     This node wrote a message to the slot's queue
    /// </summary>
    public void Written(Envelope envelope)
    {
        var now = Interlocked.Increment(ref _clock);
        if (_caughtUp)
        {
            Volatile.Write(ref _lastWrite, now);
            return;
        }

        lock (_gate)
        {
            _lastWrite = now;
            _routedThroughQueue.Remove(envelope.Id);
        }
    }

    /// <summary>
    ///     The slot's listener starts a read of up to <paramref name="maximumMessages" /> messages from the queue.
    ///     Returns the stamp to hand to <see cref="FinishRead" />, or 0 when the read cannot count: it asks for nothing
    ///     (a queue held still with <c>MaximumMessagesToReceive = 0</c>), or the slot has caught up already
    /// </summary>
    public long StartRead(int maximumMessages)
    {
        if (_caughtUp || maximumMessages <= 0) return 0;
        return Interlocked.Increment(ref _clock);
    }

    /// <summary>
    ///     The read stamped <paramref name="started" /> took <paramref name="rowCount" /> rows off the queue
    /// </summary>
    public void FinishRead(long started, int rowCount)
    {
        if (started == 0 || rowCount > 0) return;

        lock (_gate)
        {
            if (started > _lastEmptyReadStarted) _lastEmptyReadStarted = started;
        }

        tryComplete();
    }

    /// <summary>
    ///     An inbox recovery pass of the slot (<paramref name="companion" /> false) or of its companion queue found
    ///     nothing to recover
    /// </summary>
    public void RecoveryFoundNothing(bool companion)
    {
        if (_caughtUp) return;

        lock (_gate)
        {
            if (companion)
            {
                _recoveryOfCompanionIsClean = true;
            }
            else
            {
                _recoveryOfSlotIsClean = true;
            }
        }

        tryComplete();
    }

    private void tryComplete()
    {
        if (_caughtUp) return;

        // Outside the lock: the sending agent has locks of its own. A message the route hands it after this read was
        // routed under the lock, so it is still in _routedThroughQueue below
        var waitingToBeSent = messagesTheSendingAgentHolds();

        lock (_gate)
        {
            if (_caughtUp) return;
            if (!_recoveryOfSlotIsClean || !_recoveryOfCompanionIsClean) return;
            if (_lastEmptyReadStarted <= _lastWrite) return;
            if (waitingToBeSent > 0) return;

            if (_routedThroughQueue.Count > 0)
            {
                var cutoff = Stopwatch.GetTimestamp() - (long)(UnwrittenSendTimeout.TotalSeconds * Stopwatch.Frequency);
                foreach (var stale in _routedThroughQueue.Where(x => x.Value < cutoff).Select(x => x.Key).ToArray())
                {
                    _routedThroughQueue.Remove(stale);
                }

                if (_routedThroughQueue.Count > 0) return;
            }

            _caughtUp = true;
        }

        _logger.LogInformation(
            "Caught up with global partition slot {Slot} after {Elapsed}: everything waiting in its queue has been read, so its messages now go straight to the companion local queue",
            _slot.Uri, Stopwatch.GetElapsedTime(_started));
    }

    private int messagesTheSendingAgentHolds()
    {
        try
        {
            return _runtime.Endpoints.GetOrBuildSendingAgent(_slot.Uri) is ISendingQueueDepth depth ? depth.QueueDepth : 0;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Could not read the sending agent of global partition slot {Slot}", _slot.Uri);
            return 1;
        }
    }
}
