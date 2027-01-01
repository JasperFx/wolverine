using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
///     GH-7020. A listener of a global partition slot that can say when it read the slot's queue, so the node that has
///     just taken the slot knows when it has read everything that was waiting there. The PostgreSQL and SQL Server
///     database queue listeners report their reads. GH-7122: a listener that does not, on a queue that delivers in order to one consumer
///     (<see cref="Endpoint.DeliversInOrderToOneConsumer" />), catches up by a
///     round trip instead, see <see cref="GlobalPartitionCatchUp.Delivered" />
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
///             sending agent, or still in an open transaction's outbox. GH-7122: on a slot whose listener does not report
///             its reads and whose queue delivers in order to one consumer, instead every message this node routed through the queue while catching up has
///             come back through the slot's listener, and at least one has. In a queue that delivers in order to one
///             consumer, what waited ahead of them has then been handed to the companion queue. Until one comes back, the
///             slot's messages go through the queue; one that never comes back stops holding the catch-up after
///             <see cref="UnwrittenSendTimeout" />, with a warning.
///         </item>
///     </list>
///     Once caught up, the route reads one volatile flag per message. The lock below is only taken while catching up.
///     <para>
///         GH-7132. The old owner's hand-back can be late: one that failed is tried again in the background, and one that
///         waits for a handler still running there waits for it. Until it lands the rows are still the old owner's, a
///         recovery pass finds nothing, and the messages behind them in the queue or sent since would run first. So the
///         catch-up begins by waiting for the old owner (<see cref="WaitsForTheOldOwner" />): while another live node owns
///         Incoming rows at the slot's addresses, the slot's listener reads nothing, its recovery loops recover nothing,
///         and its messages go through the queue. At most for <see cref="DurabilitySettings.StaleNodeTimeout" />, after
///         which the old node would count as gone anyway, and then with a warning naming the slot. Only a recovery pass
///         that started after the wait counts for (1).
///     </para>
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

    /// <summary>
    ///     GH-7132. How often a slot waiting for its old owner asks the inbox again whether the old owner has handed its
    ///     messages back
    /// </summary>
    internal static TimeSpan HandBackRecheck { get; set; } = TimeSpan.FromMilliseconds(250);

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

    // GH-7132. True from Begin until the old owner has handed back (or the wait ran out). A recovery pass counts only if
    // it started after _waitEnded, the clock stamp taken as the wait ended
    private volatile bool _waitingForOldOwner;
    private long _waitEnded;
    private CancellationTokenSource? _watch;

    // GH-7132. Whether a recovery pass of the slot's address and of the companion queue's has finished since the wait
    // ended. The listener reads nothing before both have, so what the old owner handed back is in the companion queue
    // ahead of what the listener reads behind it
    private volatile bool _holdsReads;
    private bool _slotRecoveredSinceWait = true;
    private bool _companionRecoveredSinceWait = true;
    private Action? _readAgain;

    // GH-7122. True when the slot's listener does not report its reads, on a queue that delivers in order. Caught up then takes a round trip
    // instead of an empty read: every message this node routed through the queue while catching up has come back
    // through the slot's listener, at least one has, and so everything that waited ahead of them in the queue has been
    // handed to the companion queue before them
    private volatile bool _roundTrip;
    private bool _returnedSinceBegin;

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
    ///     GH-7132. Whether the slot is waiting for its old owner to hand its messages back. Meanwhile its listener reads
    ///     nothing from the queue and its recovery loops recover nothing
    /// </summary>
    public bool WaitsForTheOldOwner => _waitingForOldOwner;

    /// <summary>
    ///     GH-7132. Whether the slot's listener must not read its queue yet: while waiting for the old owner, and after
    ///     that until a recovery pass of each of the slot's addresses has picked up what the old owner handed back. The
    ///     messages in the queue were sent after those
    /// </summary>
    public bool HoldsReads => _holdsReads && !_caughtUp;

    /// <summary>
    ///     The slot's listener starts on this node (it took the slot, or resumed it). Called before the listener says it
    ///     is accepting, so the route never sees an accepting listener with the last ownership's caught-up flag
    /// </summary>
    /// <param name="recoversSlot">Whether an inbox recovery loop runs for the slot's own address</param>
    /// <param name="recoversCompanion">Whether an inbox recovery loop runs for the companion queue</param>
    /// <param name="waitsForTheOldOwner">
    ///     GH-7132. Whether to wait for the old owner's hand-back, until <see cref="WaitForTheOldOwnerAsync" /> finds it
    ///     done
    /// </param>
    /// <param name="roundTrip">
    ///     GH-7122. The slot's listener does not report its reads: caught up takes a round trip through the queue, see
    ///     <see cref="Delivered" />
    /// </param>
    public void Begin(bool recoversSlot, bool recoversCompanion, bool waitsForTheOldOwner = false,
        bool roundTrip = false)
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            _caughtUp = false;
            _roundTrip = roundTrip;
            _returnedSinceBegin = false;
            _recoveryOfSlotIsClean = !recoversSlot;
            _recoveryOfCompanionIsClean = !recoversCompanion;
            _lastEmptyReadStarted = -1;
            _routedThroughQueue.Clear();
            _started = Stopwatch.GetTimestamp();
            _waitingForOldOwner = waitsForTheOldOwner;
            _waitEnded = Interlocked.Increment(ref _clock);
            _slotRecoveredSinceWait = !recoversSlot;
            _companionRecoveredSinceWait = !recoversCompanion;
            _holdsReads = waitsForTheOldOwner || recoversSlot || recoversCompanion;
            previous = _watch;
            _watch = null;
        }

        cancel(previous);

        _logger.LogDebug(
            "Catching up with global partition slot {Slot}: its messages go through its queue until everything waiting there has been read",
            _slot.Uri);
    }

    /// <summary>
    ///     GH-7132. The slot's listener stopped on this node: a wait for the old owner that is still going on ends
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? watch;
        lock (_gate)
        {
            watch = _watch;
            _watch = null;
        }

        cancel(watch);
    }

    private static void cancel(CancellationTokenSource? source)
    {
        if (source == null) return;

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Over already
        }
    }

    /// <summary>
    ///     GH-7132. Asks the inbox whether another live node still owns messages at <paramref name="addresses" /> (the
    ///     slot's own and its companion queue's), and ends the wait for the old owner at once if none does. Otherwise
    ///     keeps asking in the background every <see cref="HandBackRecheck" />, and ends the wait when none does, or when
    ///     <see cref="DurabilitySettings.StaleNodeTimeout" /> has passed since <see cref="Begin" />, with a warning.
    ///     <paramref name="handedBack" /> is called as the wait ends, so the listener can read at once. Returns whether the
    ///     wait ended already
    /// </summary>
    public async Task<bool> WaitForTheOldOwnerAsync(IReadOnlyList<Uri> addresses, Action handedBack,
        CancellationToken token)
    {
        long begun;
        CancellationTokenSource watch;
        lock (_gate)
        {
            _readAgain = handedBack;
            if (!_waitingForOldOwner) return true;

            begun = _waitEnded;
            watch = CancellationTokenSource.CreateLinkedTokenSource(token);
            _watch = watch;
        }

        IReadOnlyList<int>? holders;
        try
        {
            holders = await findOtherLiveOwnersAsync(addresses, watch.Token);
        }
        catch (Exception)
        {
            watch.Dispose();
            throw;
        }

        if (holders is { Count: 0 })
        {
            endWait(begun, null);
            watch.Dispose();
            return true;
        }

        _logger.LogInformation(
            "Global partition slot {Slot} waits for node(s) {Nodes} to hand back its messages before it runs any, at most {Timeout}",
            _slot.Uri, describe(holders), _runtime.DurabilitySettings.StaleNodeTimeout);

        _ = Task.Run(() => watchForTheHandBackAsync(begun, addresses, handedBack, watch), CancellationToken.None);
        return false;
    }

    private async Task watchForTheHandBackAsync(long begun, IReadOnlyList<Uri> addresses, Action handedBack,
        CancellationTokenSource watch)
    {
        using var disposal = watch;
        var token = watch.Token;
        var timeout = _runtime.DurabilitySettings.StaleNodeTimeout;
        IReadOnlyList<int>? holders = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(HandBackRecheck, token);

                holders = await findOtherLiveOwnersAsync(addresses, token);
                if (holders is { Count: 0 })
                {
                    if (endWait(begun, null)) handedBack();
                    return;
                }

                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _started)) >= timeout)
                {
                    if (endWait(begun, holders ?? [])) handedBack();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The listener stopped, or the slot began catching up again
        }
        catch (Exception e)
        {
            // Not expected: findOtherLiveOwnersAsync catches what the stores throw. Don't hold the slot on it
            _logger.LogError(e, "Error waiting for the old owner of global partition slot {Slot} to hand back its messages",
                _slot.Uri);
            if (endWait(begun, holders ?? [])) handedBack();
        }
    }

    // False when this wait is not the current one any more
    private bool endWait(long begun, IReadOnlyList<int>? stillHolding)
    {
        lock (_gate)
        {
            if (_waitEnded != begun || !_waitingForOldOwner) return false;

            _waitEnded = Interlocked.Increment(ref _clock);
            _waitingForOldOwner = false;
            _watch = null;
        }

        if (stillHolding == null)
        {
            _logger.LogDebug("Nothing of global partition slot {Slot} is held by another node", _slot.Uri);
        }
        else
        {
            _logger.LogWarning(
                "Global partition slot {Slot} goes on without the messages node(s) {Nodes} still hold after {Timeout} (the StaleNodeTimeout). When they are handed back, they can run after newer messages of their groups. See GH-7132",
                _slot.Uri, describe(stillHolding), _runtime.DurabilitySettings.StaleNodeTimeout);
        }

        return true;
    }

    private static string describe(IReadOnlyList<int>? nodes)
        => nodes == null || nodes.Count == 0 ? "(unknown)" : string.Join(", ", nodes);

    /// <summary>
    ///     The live nodes other than this one that own Incoming rows at <paramref name="addresses" /> in any message store.
    ///     Null when that can't be told, because a store or the node table could not be read
    /// </summary>
    private async Task<IReadOnlyList<int>?> findOtherLiveOwnersAsync(IReadOnlyList<Uri> addresses,
        CancellationToken token)
    {
        try
        {
            var self = _runtime.DurabilitySettings.AssignedNodeNumber;
            var owners = new HashSet<int>();
            foreach (var store in await _runtime.Stores.FindAllAsync())
            {
                foreach (var address in addresses)
                {
                    owners.UnionWith(await store.FindOwnersOfIncomingAsync(address, token));
                }
            }

            owners.Remove(self);
            owners.Remove(Transports.TransportConstants.AnyNode);
            if (owners.Count == 0) return [];

            // Live as the leader judges it: a heartbeat within the StaleNodeTimeout. A node that is gone, or about to be
            // counted gone, has its messages released by the orphan sweep instead, as when a node dies
            var staleTime = _runtime.DurabilitySettings.Clock.GetUtcNow()
                .Subtract(_runtime.DurabilitySettings.StaleNodeTimeout);
            var nodes = await _runtime.Storage.Nodes.LoadAllNodesAsync(token);

            return nodes
                .Where(x => owners.Contains(x.AssignedNodeNumber) && x.LastHealthCheck >= staleTime)
                .Select(x => x.AssignedNodeNumber)
                .Distinct()
                .OrderBy(x => x)
                .ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Could not tell whether another node still holds messages of global partition slot {Slot}",
                _slot.Uri);
            return null;
        }
    }

    /// <summary>
    ///     GH-7132. Stamp the start of an inbox recovery pass, for <see cref="RecoveryFoundNothing(bool, long)" />
    /// </summary>
    public long StartRecoveryPass() => Interlocked.Increment(ref _clock);

    /// <summary>
    ///     GH-7132. An inbox recovery pass of the slot (<paramref name="companion" /> false) or of its companion queue that
    ///     started at <paramref name="passStarted" /> has finished, whatever it found, and has handed what it recovered to
    ///     the companion queue. Once a pass of each address that started after the wait for the old owner has, the
    ///     listener may read the queue
    /// </summary>
    public void RecoveryPassFinished(bool companion, long passStarted)
    {
        if (!_holdsReads) return;

        Action? readAgain;
        lock (_gate)
        {
            if (_waitingForOldOwner || passStarted <= _waitEnded) return;

            if (companion)
            {
                _companionRecoveredSinceWait = true;
            }
            else
            {
                _slotRecoveredSinceWait = true;
            }

            if (!_slotRecoveredSinceWait || !_companionRecoveredSinceWait || !_holdsReads) return;

            _holdsReads = false;
            readAgain = _readAgain;
        }

        readAgain?.Invoke();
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
    ///     GH-7122. The slot's listener handed <paramref name="envelope" /> to the companion queue. On a slot that catches up
    ///     by a round trip, a message this node routed through the queue while catching up has come back, behind
    ///     everything that waited ahead of it in the queue
    /// </summary>
    public void Delivered(Envelope envelope)
    {
        if (_caughtUp || !_roundTrip) return;

        lock (_gate)
        {
            if (!_routedThroughQueue.Remove(envelope.Id)) return;
            _returnedSinceBegin = true;
        }

        tryComplete();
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
    public void RecoveryFoundNothing(bool companion) => RecoveryFoundNothing(companion, StartRecoveryPass());

    /// <summary>
    ///     An inbox recovery pass that started at <paramref name="passStarted" /> (see <see cref="StartRecoveryPass" />)
    ///     found nothing to recover. GH-7132: it doesn't count while waiting for the old owner, nor if it started before
    ///     that wait ended, when the old owner may not have handed its messages back yet
    /// </summary>
    public void RecoveryFoundNothing(bool companion, long passStarted)
    {
        RecoveryPassFinished(companion, passStarted);
        if (_caughtUp) return;

        lock (_gate)
        {
            if (_waitingForOldOwner || passStarted <= _waitEnded) return;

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
        var givenUpOn = 0;

        lock (_gate)
        {
            if (_caughtUp) return;
            if (_waitingForOldOwner) return;
            if (!_recoveryOfSlotIsClean || !_recoveryOfCompanionIsClean) return;
            if (_roundTrip ? !_returnedSinceBegin : _lastEmptyReadStarted <= _lastWrite) return;
            if (waitingToBeSent > 0) return;

            if (_routedThroughQueue.Count > 0)
            {
                var cutoff = Stopwatch.GetTimestamp() - (long)(UnwrittenSendTimeout.TotalSeconds * Stopwatch.Frequency);
                var stale = _routedThroughQueue.Where(x => x.Value < cutoff).Select(x => x.Key).ToArray();
                foreach (var id in stale)
                {
                    _routedThroughQueue.Remove(id);
                }

                if (_routedThroughQueue.Count > 0) return;

                // GH-7122. On a broker the message never came back through the slot's listener: it expired, the broker
                // dead-lettered it, or its transaction rolled back. Whatever was queued ahead of it may still be there
                if (_roundTrip && stale.Length > 0) givenUpOn = stale.Length;
            }

            _caughtUp = true;
        }

        if (givenUpOn > 0)
        {
            _logger.LogWarning(
                "Global partition slot {Slot} stopped waiting for {Count} message(s) it sent through its queue to come back after {Timeout} (the catch-up's UnwrittenSendTimeout), and takes the local shortcut again. Messages still waiting in the queue can run after newer messages of their groups. See GH-7122",
                _slot.Uri, givenUpOn, UnwrittenSendTimeout);
        }

        _logger.LogInformation(
            "Caught up with global partition slot {Slot} after {Elapsed}: everything waiting in its queue has been received, so its messages now go straight to the companion local queue",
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
