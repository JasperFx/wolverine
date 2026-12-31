using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// Recovers dormant ("globally owned", i.e. <c>owner_id = 0</c>) inbox messages for a *single* listening
/// endpoint, completely outside of the <c>DurabilityAgent</c>. This exists for endpoints whose listener is
/// only ever active on one node — <see cref="ListenerScope.Exclusive"/> and
/// <see cref="ListenerScope.PinnedToLeader"/> — where the per-database durability agent may well be assigned
/// to a *different* node than the one hosting the listener, and inbox recovery is gated on the *local*
/// listener circuit being <see cref="ListeningStatus.Accepting"/>. See GH-3590.
///
/// This works purely against the <see cref="IMessageStore"/> surface, so every store (RDBMS family, RavenDb,
/// CosmosDb, and any future store) gets it for free, and it sweeps every database that could hold inbox rows
/// for the listener: the main store, every tenant database, and every ancillary store.
/// </summary>
public class ListenerInboxRecovery
{
    private readonly IListenerCircuit _circuit;
    private readonly ILogger _logger;
    private readonly IWolverineRuntime _runtime;

    public ListenerInboxRecovery(IWolverineRuntime runtime, IListenerCircuit circuit, ILogger logger)
    {
        _runtime = runtime;
        _circuit = circuit;
        _logger = logger;
    }

    /// <summary>
    /// GH-6331. Whether this node still owns the listener as far as the database is concerned. Asked during a pass as
    /// well: a node can lose its database lock between reading messages and claiming them
    /// </summary>
    internal Func<bool> MayRecover { get; init; } = () => true;

    /// <summary>
    /// Sweep every known message store for dormant incoming envelopes addressed to this listener, reassign
    /// them to the current node, and enqueue them directly into the listener. Returns the number of envelopes
    /// that were recovered.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken token = default)
    {
        MayHaveMore = false;
        LastPassWasComplete = false;
        _readToTheEnd = true;

        if (_circuit.Status != ListeningStatus.Accepting)
        {
            return 0;
        }

        var complete = true;

        IReadOnlyList<IMessageStore> stores;
        try
        {
            // Note that this deliberately goes through MessageStoreCollection instead of the "Main" store so
            // that separate-database-per-tenant systems hit *every* tenant database, dynamic tenant sources are
            // refreshed on each sweep, and ancillary stores are covered too.
            stores = await _runtime.Stores.FindAllAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to determine the message stores for inbox recovery of listener {Uri}",
                _circuit.Endpoint.Uri);
            return 0;
        }

        var total = 0;
        foreach (var store in stores)
        {
            if (token.IsCancellationRequested || _circuit.Status != ListeningStatus.Accepting || !MayRecover())
            {
                complete = false;
                break;
            }

            try
            {
                total += await recoverFromStoreAsync(store, token);
            }
            catch (Exception e)
            {
                complete = false;

                // One bad database (a tenant that just got dropped, a transient outage) must not abort the
                // sweep of the others.
                _logger.LogError(e,
                    "Error trying to recover inbox messages for listener {Uri} from message store {Store}",
                    _circuit.Endpoint.Uri, store.Name);
            }
        }

        LastPassWasComplete = complete && _readToTheEnd;
        return total;
    }

    /// <summary>
    /// GH-7020. Whether the last <see cref="RecoverAsync"/> read every message store to the end of its rows for this
    /// listener, without an error and without being stopped part way
    /// </summary>
    internal bool LastPassWasComplete { get; private set; }

    private bool _readToTheEnd;

    /// <summary>
    /// GH-6779. Whether the last <see cref="RecoverAsync"/> stopped with messages likely left for this listener,
    /// because it ran for its time budget or waited that long for the listener to have room. The polling loop goes
    /// straight on with the next sweep when it did, rather than waiting a whole polling interval first. A sweep that
    /// stopped at <see cref="DurabilitySettings.InboxRecoveryMaxPagesPerPass"/> waits for the next poll
    /// </summary>
    internal bool MayHaveMore { get; private set; }

    private async Task<int> recoverFromStoreAsync(IMessageStore store, CancellationToken token)
    {
        var total = 0;

        // GH-7159. Every address this listener's rows can carry in this store, not just its own: with a database per
        // tenant, the listener of each database stamps that database's address on its rows
        foreach (var destination in _circuit.Endpoint.InboxAddressesIn(store))
        {
            if (token.IsCancellationRequested || _circuit.Status != ListeningStatus.Accepting || !MayRecover())
            {
                _readToTheEnd = false;
                break;
            }

            total += await recoverFromAddressAsync(store, destination, token);
        }

        return total;
    }

    private async Task<int> recoverFromAddressAsync(IMessageStore store, Uri destination, CancellationToken token)
    {
        var total = 0;

        // GH-6779. A drain: once the listener is full, wait (within the polling time) for it to come down to its
        // restart limit and go on, rather than stopping until the next poll
        var room = new ListenerRecoveryRoom(_circuit, () => DetermineSweepCapacity(_circuit) > 0);
        var result = await RecoveryDrain.RunAsync(async t =>
            {
                var (recovered, page) = await sweepOnceAsync(store, destination, t);
                total += recovered;
                return page;
            }, _runtime.DurabilitySettings.InboxRecoveryMaxPagesPerPass,
            _runtime.DurabilitySettings.ScheduledJobPollingTime, room.Check, token);

        // Out of time, or out of patience waiting for room. A sweep stopped by the page cap waits for the next poll,
        // as the cap means it to
        if (result.StoppedBy is RecoveryDrainStop.Budget or RecoveryDrainStop.NoRoom) MayHaveMore = true;

        // GH-7020. Only a drain that read to the end of this store's rows says nothing is left there
        if (result.StoppedBy != RecoveryDrainStop.ShortPage) _readToTheEnd = false;

        return total;
    }

    // One sweep: as many envelopes as the listener has room for, loaded and claimed a page at a time, then handed to
    // the listener together in sent order
    private async Task<(int Recovered, RecoveryPage Page)> sweepOnceAsync(IMessageStore store, Uri destination,
        CancellationToken token)
    {
        // How much this sweep may hand the listener right now, within its buffering limits. NOT
        // DeterminePageSize, which is also bounded by RecoveryBatchSize: that is the size of one page, and
        // using it as the batch cap would hand each page over separately again.
        var cap = DetermineSweepCapacity(_circuit);
        if (cap <= 0)
        {
            // Filled up since the drain found room for it
            return (0, RecoveryPage.Halt(0, 0));
        }

        // GH-4863. Load and claim every page the cap allows BEFORE enqueueing any of them, then enqueue
        // the whole batch in sent order. The page query carries no ORDER BY, and none would be reliable:
        // the id generator is user-replaceable and its default (NewId's sequential guid) sorts
        // differently on every database. Enqueueing page by page in query order therefore ran a global
        // partition slot's backlog on its new owner in an arbitrary order -- messages sharing a group id,
        // which the previous owner had been running strictly in sequence, interleaved on the gaining
        // node. SentAt is stamped when the envelope is created, travels inside the body, and is the one
        // ordering key every store and every id generator share.
        var batch = new List<Envelope>();
        var exhausted = false;
        while (batch.Count < cap && !token.IsCancellationRequested)
        {
            var pageSize = Math.Min(_runtime.DurabilitySettings.RecoveryBatchSize, cap - batch.Count);
            var page = await store.LoadPageOfGloballyOwnedIncomingAsync(destination, pageSize);
            if (page.Count == 0)
            {
                exhausted = true;
                break;
            }

            // Ensure each recovered envelope carries a reference to the store it was loaded from. This is
            // critical for ancillary stores: without it the envelope's Store property is null and
            // DelegatingMessageInbox falls back to the main store when marking the envelope as handled --
            // leaving it stuck as "Incoming" in the ancillary store. See GH-2318.
            foreach (var envelope in page)
            {
                envelope.Store ??= store;
            }

            // GH-6805. Read BEFORE the claim. The claim only takes rows still Incoming, and an execution here marks its
            // row handled before it stops counting as in flight, so a message that finishes between this read and the
            // claim is not claimed at all. Read after the claim instead, it could be claimed, then finish, then be
            // missed here and queued a second time. GH-7159: by the listener's own address, the one its receiver
            // answers to, whichever of its addresses the rows carry
            var inFlight = InFlightEnvelopes.Find(_runtime, _circuit.Endpoint.Uri, page);

            // Claim each page before enqueueing it, so the next page query (owner 0 only) never returns
            // the same row and no other sweep can take it in the meantime.
            var claimed = await store.TryClaimIncomingAsync(_runtime.DurabilitySettings.AssignedNodeNumber, page);
            if (claimed.Count == 0)
            {
                // Another recovery pass claimed these candidates first. It owns the enqueue now.
                break;
            }

            // GH-6805. This node was taken for dead while it kept working, and the orphan sweep handed back rows it is
            // still running. They stay claimed by this node, as they were before the sweep, and the copy already in
            // memory finishes them. Queueing them again would run each one twice here
            var toEnqueue = InFlightEnvelopes.Without(claimed, inFlight, out var skipped);
            if (skipped > 0)
            {
                _logger.LogDebug(
                    "Skipped {Count} recovered messages for single node listener {Listener} that are still in flight on this node",
                    skipped, destination);
            }

            batch.AddRange(toEnqueue);

            if (page.Count < pageSize)
            {
                exhausted = true;
                break;
            }
        }

        if (batch.Count == 0)
        {
            return (0, exhausted ? RecoveryPage.Final(0) : RecoveryPage.Halt(cap, 0));
        }

        var ordered = OrderForReplay(batch);

        // GH-3680. See the matching comment in DestinationRecovery: once these rows are owned by this live node, only
        // this node can ever give them back. So whatever the listener does not take is released, whether the hand-off
        // failed (the circuit tripped between the status check above and here) or this node lost the listener since the
        // page was read. Nothing waits for a pass when a listener stops or loses its database lock, and another node may
        // own the listener by now. One envelope at a time, because releasing one the listener already took would let it
        // run twice.
        var taken = 0;
        foreach (var envelope in ordered)
        {
            if (token.IsCancellationRequested || !MayRecover())
            {
                _logger.LogInformation(
                    "This node no longer owns single node listener {Listener}. Releasing {Count} recovered messages back to any node",
                    destination, ordered.Count - taken);
                break;
            }

            try
            {
                await _circuit.EnqueueDirectlyAsync([envelope]);
                taken++;
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Error trying to enqueue {Count} recovered messages into single node listener {Listener}. Releasing them back to any node so that they are recovered on a later sweep",
                    ordered.Count - taken, destination);
                break;
            }
        }

        if (taken < ordered.Count)
        {
            await RecoveredInboxRelease.ReleaseAsync(store, destination, ordered.Skip(taken).ToArray(),
                _runtime.DurabilitySettings, _logger);
            return (taken, RecoveryPage.Halt(cap, batch.Count));
        }

        _logger.RecoveredIncoming(batch);
        _logger.LogInformation(
            "Recovered {Count} messages from the inbox of {Store} for single node listener {Listener}",
            batch.Count, store.Name, destination);

        return (batch.Count, exhausted ? RecoveryPage.Final(batch.Count) : new RecoveryPage(batch.Count, batch.Count));
    }

    /// <summary>
    /// GH-7020. Whether no message store holds a message for <paramref name="endpoint"/> that is waiting for any node
    /// to recover it, as a recovery pass would find. False when a store cannot be read
    /// </summary>
    internal static async Task<bool> NothingToRecoverAsync(IWolverineRuntime runtime, Endpoint endpoint)
    {
        try
        {
            foreach (var store in await runtime.Stores.FindAllAsync())
            {
                // GH-7159. At every address a recovery pass looks for
                foreach (var destination in endpoint.InboxAddressesIn(store))
                {
                    if ((await store.LoadPageOfGloballyOwnedIncomingAsync(destination, 1)).Count > 0) return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// GH-4863. The order recovered envelopes are handed to the listener: by the time they were sent, with
    /// the id as a deterministic tie-break. Within a group id that is the order the previous owner was
    /// running them in, so a slot's backlog resumes on its new owner where it left off instead of in the
    /// page query's arbitrary order.
    /// </summary>
    internal static IReadOnlyList<Envelope> OrderForReplay(IReadOnlyList<Envelope> envelopes)
    {
        return envelopes.OrderBy(x => x.SentAt).ThenBy(x => x.Id).ToList();
    }

    /// <summary>
    /// GH-4863. How many recovered envelopes one sweep may hand the listener before it has to let the queue
    /// drain: the room left under the endpoint's buffering limits. Pages are read within this, ordered as one
    /// batch, and enqueued together.
    /// </summary>
    internal static int DetermineSweepCapacity(IListenerCircuit listener)
    {
        if (listener.Status != ListeningStatus.Accepting)
        {
            return 0;
        }

        var capacity = listener.Endpoint.BufferingLimits.Maximum - listener.QueueCount - 1;
        return capacity < 0 ? 0 : capacity;
    }

    /// <summary>
    /// Mirrors <see cref="RecoverIncomingMessagesCommand.DeterminePageSize"/> -- a latched or too busy listener
    /// recovers nothing, and the page never pushes the listener past its buffering limits.
    /// </summary>
    internal static int DeterminePageSize(IListenerCircuit listener, DurabilitySettings settings)
    {
        if (listener.Status != ListeningStatus.Accepting)
        {
            return 0;
        }

        var pageSize = settings.RecoveryBatchSize;

        if (pageSize + listener.QueueCount > listener.Endpoint.BufferingLimits.Maximum)
        {
            pageSize = listener.Endpoint.BufferingLimits.Maximum - listener.QueueCount - 1;
        }

        return pageSize < 0 ? 0 : pageSize;
    }
}

/// <summary>
/// Background poller that drives <see cref="ListenerInboxRecovery"/> for a durable listening endpoint whose
/// listener is only active on one node. A single sweep at startup is not sufficient: orphan release for a dead
/// node (<c>owner_id</c> back to 0) happens later, on whichever node holds that database's durability agent, so
/// dormant rows can appear *after* the exclusive listener has already restarted on its new node. Polling also
/// naturally picks up newly provisioned tenant databases.
/// </summary>
internal class ListenerInboxRecoveryLoop : IDisposable
{
    private readonly CancellationTokenSource _cancellation;
    private readonly IListenerCircuit _circuit;
    private readonly ILogger _logger;
    private readonly ListenerInboxRecovery _recovery;
    private readonly TimeSpan _pollingTime;
    private readonly Task _task;
    private readonly Func<bool> _mayRecover;
    private readonly Action? _foundNothing;
    private readonly Func<bool>? _catchingUp;
    private readonly TimeSpan _catchUpRepeat;
    private readonly Func<bool>? _heldBack;
    private readonly Func<long>? _startPass;
    private readonly Action<long>? _foundNothingSince;
    private readonly Action<long>? _passFinished;

    /// <param name="foundNothing">
    ///     GH-7020. Called after every pass that ran against every message store, found nothing to recover and left
    ///     nothing behind
    /// </param>
    /// <param name="catchingUp">
    ///     GH-7126. True while the slot this loop recovers for catches up. A pass that recovered messages is then followed
    ///     by the next one soon, not a polling interval later, because only a pass that finds nothing lets it catch up
    /// </param>
    /// <param name="heldBack">
    ///     GH-7132. True while the slot this loop recovers for waits for its old owner to hand its messages back. No pass
    ///     runs meanwhile, and the loop looks again soon
    /// </param>
    /// <param name="startPass">
    ///     GH-7132. Stamps the start of a pass, handed to <paramref name="foundNothingSince" />
    /// </param>
    /// <param name="foundNothingSince">
    ///     GH-7132. As <paramref name="foundNothing" />, with the stamp <paramref name="startPass" /> gave the pass as it
    ///     started
    /// </param>
    /// <param name="passFinished">
    ///     GH-7132. Called after every pass, whatever it found, with the stamp <paramref name="startPass" /> gave it
    /// </param>
    public ListenerInboxRecoveryLoop(IWolverineRuntime runtime, IListenerCircuit circuit, ILogger logger,
        Func<bool>? mayRecover = null, Action? foundNothing = null, Func<bool>? catchingUp = null,
        Func<bool>? heldBack = null, Func<long>? startPass = null, Action<long>? foundNothingSince = null,
        Action<long>? passFinished = null)
    {
        _circuit = circuit;
        _mayRecover = mayRecover ?? (() => true);
        _foundNothing = foundNothing;
        _catchingUp = catchingUp;
        _heldBack = heldBack;
        _startPass = startPass;
        _foundNothingSince = foundNothingSince;
        _passFinished = passFinished;
        _logger = logger;
        _recovery = new ListenerInboxRecovery(runtime, circuit, logger) { MayRecover = _mayRecover };
        _pollingTime = runtime.DurabilitySettings.ScheduledJobPollingTime;
        _catchUpRepeat = runtime.DurabilitySettings.CatchUpRecoveryRepeat;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(runtime.DurabilitySettings.Cancellation);

        _task = Task.Run(() => pollAsync(_cancellation.Token), _cancellation.Token);
    }

    private async Task pollAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            // GH-6331: a fenced listener without its database lock is not the owner, whatever its status says
            if (_circuit.Status != ListeningStatus.Accepting || !_mayRecover())
            {
                // The circuit is latched, paused, or stopped. Keep the loop alive so a Restarter-driven
                // recovery of the *listener* resumes inbox recovery without any extra wiring.
                if (!await delayAsync(token)) return;
                continue;
            }

            // GH-7132. The slot waits for its old owner to hand its messages back: nothing is recovered before it has
            if (_heldBack != null && _heldBack())
            {
                if (!await delayAsync(token, _catchUpRepeat < _pollingTime ? _catchUpRepeat : _pollingTime)) return;
                continue;
            }

            var repeatSoon = false;
            var passStarted = _startPass?.Invoke() ?? 0;
            try
            {
                var recovered = await _recovery.RecoverAsync(token);

                // GH-7126. The same pass as always, only sooner: a slot that is catching up waits for one that finds nothing
                repeatSoon = recovered > 0 && _catchingUp != null && _catchingUp() && _catchUpRepeat < _pollingTime;

                // GH-7108. Not once this loop was stopped: the slot may have started again since, with messages handed back
                // to it after this pass looked, and what the pass found says nothing about those
                if (recovered == 0 && _recovery.LastPassWasComplete && !_recovery.MayHaveMore &&
                    !token.IsCancellationRequested)
                {
                    _foundNothing?.Invoke();
                    _foundNothingSince?.Invoke(passStarted);
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error while recovering inbox messages for single node listener {Uri}",
                    _circuit.Endpoint.Uri);
            }

            // GH-7132. Whatever it found, even after an error, so a store that can't be read never holds the slot's
            // listener for good
            if (!token.IsCancellationRequested) _passFinished?.Invoke(passStarted);

            // GH-6779. A sweep that ran out of time, or waited that long for room, likely left messages behind: go on
            // with the next one now. It already spent about a polling interval
            if (_recovery.MayHaveMore) continue;

            if (!await delayAsync(token, repeatSoon ? _catchUpRepeat : _pollingTime)) return;
        }
    }

    private Task<bool> delayAsync(CancellationToken token) => delayAsync(token, _pollingTime);

    private static async Task<bool> delayAsync(CancellationToken token, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _cancellation.SafeDispose();
        _task.SafeDispose();
    }
}
