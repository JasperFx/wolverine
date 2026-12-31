using System.Collections.Concurrent;
using JasperFx.Blocks;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. One slot of the actor topology: the actors this node keeps in memory for the slot while it owns the
///     slot, each with its own mailbox. Ownership is global partitioning's: the node whose exclusive listener holds the
///     slot's sharded endpoint owns the slot, and the slot's companion local queue runs the mailboxes.
/// </summary>
internal sealed class ActorSlot : IActorSlot, IFencedByHeartbeat
{
    private readonly ConcurrentDictionary<string, ActorActivation> _activations = new(StringComparer.Ordinal);
    private readonly object _ownership = new();
    private int _generation;
    private bool _owned;

    public ActorSlot(ActorTopology topology, Endpoint external, Endpoint companion, int index)
    {
        Topology = topology;
        External = external;
        Companion = companion;
        Index = index;
        Reminders = new ActorSlotReminders(() => Clock.GetUtcNow());
    }

    public ActorTopology Topology { get; }

    /// <summary>
    ///     The slot's sharded endpoint on the external transport. Its exclusive listener decides which node owns the slot
    /// </summary>
    public Endpoint External { get; }

    /// <summary>
    ///     The slot's companion local queue, where every message for the slot's actors runs in its actor's mailbox
    /// </summary>
    public Endpoint Companion { get; }

    public int Index { get; }

    /// <summary>
    ///     Bumped every time the slot stops on this node, so an activation from an earlier ownership never feeds an
    ///     instance back into a later one
    /// </summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>
    ///     Whether this node owns the slot right now
    /// </summary>
    public bool IsOwned
    {
        get
        {
            lock (_ownership) return _owned;
        }
    }

    /// <summary>
    ///     Called by the slot's listener when this node starts listening to the slot. Also called when a listener that
    ///     still owns the slot resumes after back pressure or a pause, which changes nothing
    /// </summary>
    public ValueTask AcquiredAsync(IWolverineRuntime runtime)
    {
        lock (_ownership)
        {
            if (_owned) return ValueTask.CompletedTask;
            _owned = true;
            _fencedOut = false;

            // Anything still in memory from an earlier ownership of this slot is stale by now
            DropAll();

            // Before a message can change a reminder: the slot takes messages while its reminders are still being read
            Reminders.BeginLoad();

            if (runtime is WolverineRuntime { Actors: ActorRuntime } wolverineRuntime)
            {
                // GH-7105. Before anything of the slot runs. Null for a slot that is fenced some other way
                _ownershipFence?.Dispose();
                _ownershipFence = IsHeldWhenOutOfTouch(wolverineRuntime)
                    ? wolverineRuntime.NodeController?.FenceOwnership(ExclusiveListenerAgent.AgentUriFor(External), this)
                    : null;

                _owner = ActorSlotOwnership.Start(this, wolverineRuntime);
                _limitSignal = _owner;
            }
        }

        return ValueTask.CompletedTask;
    }

    private ActorSlotOwnership? _owner;

    // GH-6944. The owner, read without the ownership lock by an actor becoming resident under its own lock: AcquiredAsync
    // takes the activation locks (DropAll) while it holds the ownership lock, so taking them the other way round could
    // deadlock
    private volatile ActorSlotOwnership? _limitSignal;

    internal void RequestLimitCheck() => _limitSignal?.RequestLimitCheck();

    /// <summary>
    ///     GH-6256. Completes once the slot's registered actors have been loaded into memory after this node acquired it
    /// </summary>
    internal Task Loaded
    {
        get
        {
            lock (_ownership) return _owner?.Loaded ?? Task.CompletedTask;
        }
    }

    /// <summary>
    ///     GH-6339. Completes once the slot's paused actors have been marked paused after this node acquired it. A mailbox
    ///     waits for it before it dispatches its first message, so a paused actor's messages are held after a handover
    ///     even when they arrive before the slot's registry rows are read
    /// </summary>
    internal Task PausesLoaded
    {
        get
        {
            lock (_ownership) return _owner?.PausesLoaded ?? Task.CompletedTask;
        }
    }

    /// <summary>
    ///     GH-6256. The slot's background work while this node owns it, or null
    /// </summary>
    internal ActorSlotOwnership? Ownership
    {
        get
        {
            lock (_ownership) return _owner;
        }
    }

    /// <summary>
    ///     Called by the slot's listener when this node gives the slot up, after the companion queue drained: the
    ///     running handlers finished or the drain timed out, and the queued messages went back to the inbox for the
    ///     slot's next owner
    /// </summary>
    public async ValueTask ReleasedAsync(IWolverineRuntime runtime)
    {
        lock (_ownership)
        {
            if (!_owned) return;
            _owned = false;
        }

        // Normally already stopped by ReleasingAsync, before the drain
        await stopOwnershipAsync();

        // GH-6452. A long-running step still running here outlived the drain. The execution timeout no longer bounds a
        // step, so stop it now rather than let it run on alongside the slot's next owner
        foreach (var activation in _activations.Values)
        {
            activation.InterruptStep();
        }

        // GH-6957. Best effort, and before the slot can start anywhere else: this is still inside the stop of the
        // slot's listener
        try
        {
            await passivateForHandoverAsync(runtime);
        }
        catch (Exception e)
        {
            runtime.Logger.LogWarning(e, "Could not run {Method} for the actors of slot {Slot}",
                ActorLifecycleMethods.OnPassivating, External.Uri);
        }

        DropAll();
        _fencedOut = false;
        _ownershipFence = null;
    }

    // GH-7105. Set while this node owns a slot that nothing but the leader's assignment keeps a second node off
    private volatile OwnershipFence? _ownershipFence;

    /// <summary>
    ///     GH-7105. Whether this slot is held by its node's own heartbeat: only in a cluster, and only where the slot's
    ///     transport has nothing of its own to keep the last owner from going on
    /// </summary>
    internal bool IsHeldWhenOutOfTouch(WolverineRuntime runtime) =>
        Topology.HoldsSlotsWhenOutOfTouch && runtime.Options.Durability.Mode == DurabilityMode.Balanced &&
        !ActorTopology.SchemesWithAFenceOfTheirOwn.Contains(External.Uri.Scheme);

    /// <summary>
    ///     GH-7105. This node was out of touch, frozen or cut off from the message store, for so long that the slot may belong
    ///     to another node by now, and it has not found out yet. Always false for a slot that is fenced some other way
    /// </summary>
    internal bool IsOutOfTouch => _ownershipFence is { } fence && fence.IsInDoubt;

    bool IActorSlot.IsOutOfTouch => IsOutOfTouch;

    void IFencedByHeartbeat.OwnershipInDoubt()
    {
        foreach (var activation in _activations.Values)
        {
            activation.Evict();

            // Another owner may have written the actor's registry row since
            activation.IsRegistered = false;
        }
    }

    async Task IFencedByHeartbeat.ReloadAsync(CancellationToken cancellation)
    {
        if (Ownership is { } ownership) await ownership.ReloadAsync(cancellation);
    }

    void IFencedByHeartbeat.OwnershipConfirmed() => runHeld();

    // GH-6945. Whether the slot's listener has lost (or not yet taken) the database lock that fences the slot's owner
    private volatile bool _fencedOut;

    /// <summary>
    ///     GH-6945. With <c>DurabilitySettings.FenceExclusiveDatabaseQueueListeners</c> on, whether the slot's listener
    ///     is without the database lock that fences the slot's owner: it lost it, or has not taken it yet. Another
    ///     session may hold it, and with it the slot, so the slot hands no message from its mailboxes to a handler and
    ///     keeps no actor in memory meanwhile. Always false with the fence off. GH-7105: the same goes for a slot without
    ///     that fence while its node does not know whether it still owns it
    /// </summary>
    internal bool IsFencedOut => _fencedOut || IsOutOfTouch;

    /// <summary>
    ///     GH-6945. The slot's listener no longer holds its database lock. Hold every mailbox where it is and forget the
    ///     actors in memory. A message already running carries on, and its copy of the actor is not kept
    /// </summary>
    internal void FenceLost()
    {
        _fencedOut = true;
        foreach (var activation in _activations.Values)
        {
            activation.Evict();
        }
    }

    /// <summary>
    ///     GH-6945. The slot's listener holds its database lock again: the held mailboxes go on, in order, loading their
    ///     actors from storage
    /// </summary>
    internal void FenceRegained()
    {
        _fencedOut = false;
        runHeld();
    }

    private void runHeld()
    {
        var mailbox = Mailbox;
        foreach (var activation in _activations.Values)
        {
            if (activation.TryRunHeld()) mailbox?.RunResumed(activation);
        }
    }

    /// <summary>
    ///     GH-6257. Called by the slot's listener before it drains the companion queue on a real stop: stop the eager
    ///     load, the passivation loop and the reminder timer, so nothing new is put into a mailbox that is draining
    /// </summary>
    public ValueTask ReleasingAsync(IWolverineRuntime runtime)
    {
        // GH-7105. Nothing confirms the slot any more. If it is in doubt it stays held, so the drain hands its messages back
        // instead of running them
        _ownershipFence?.Dispose();
        return stopOwnershipAsync();
    }

    /// <summary>
    ///     GH-6255. The execution block of the slot's companion local queue: a mailbox per actor, keyed by the actor id
    ///     on the envelope
    /// </summary>
    public IBlock<Envelope> BuildMailbox(int boundedCapacity, Func<Envelope, CancellationToken, Task> execute,
        IHandlerPipeline pipeline)
    {
        return new ActorMailboxBlock(this, Topology.MaxConcurrentActorsPerSlot, boundedCapacity, execute, pipeline,
            Topology.ReminderRetryDelay);
    }

    private async ValueTask stopOwnershipAsync()
    {
        ActorSlotOwnership? ownership;
        lock (_ownership)
        {
            ownership = _owner;
            _owner = null;
            _limitSignal = null;
        }

        if (ownership != null)
        {
            await ownership.StopAsync();
        }
    }

    /// <summary>
    ///     GH-6257. The reminders of this slot's actors, while this node owns the slot
    /// </summary>
    public ActorSlotReminders Reminders { get; }

    /// <summary>
    ///     GH-6257. The mailbox block of the slot's current listener, which reminders are delivered into
    /// </summary>
    public ActorMailboxBlock? Mailbox { get; set; }

    /// <summary>
    ///     GH-6343. The actor runtime's instruments, set when the actor runtime is built
    /// </summary>
    internal ActorMetrics? Metrics { get; set; }

    /// <summary>
    ///     GH-6942 / GH-6943. The actor runtime, set when it is built: an activation reads its actor type's mailbox limit
    ///     and failure budget from it, and parks its actor through it
    /// </summary>
    internal ActorRuntime? Actors { get; set; }

    /// <summary>
    ///     GH-6410. The application's clock (<see cref="DurabilitySettings.Clock" />), set when the actor runtime is
    ///     built. The slot's reminders come due on it, and (GH-6821) its actors' last activity is stamped with it
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    ///     The activation for an actor, created on first use. Never one that has been dropped
    /// </summary>
    public ActorActivation Activate(string actorUri)
    {
        while (true)
        {
            var activation = _activations.GetOrAdd(actorUri, static (uri, slot) => new ActorActivation(slot, uri), this);
            if (!activation.IsDropped) return activation;

            // Lost a race with its removal; the removal takes it out of the dictionary right after marking it
            _activations.TryRemove(new KeyValuePair<string, ActorActivation>(actorUri, activation));
        }
    }

    /// <summary>
    ///     GH-6405. Hold one actor still, activating it if it is not in memory. Never pauses an activation that was dropped
    ///     meanwhile, which the next message would not find
    /// </summary>
    public ActorActivation Pause(string actorUri, string? reason)
    {
        while (true)
        {
            var activation = Activate(actorUri);
            if (activation.Pause(reason))
            {
                // GH-6939 / 2.3. Asks already waiting are refused now, not run after the resume
                Mailbox?.RefuseHeldAsks(activation);
                return activation;
            }
        }
    }

    /// <summary>
    ///     GH-6943. Park one actor, activating it if it is not in memory, as <see cref="Pause" /> does
    /// </summary>
    public ActorActivation Park(string actorUri, string reason)
    {
        while (true)
        {
            var activation = Activate(actorUri);
            if (activation.Park(reason))
            {
                Mailbox?.RefuseHeldAsks(activation);
                return activation;
            }
        }
    }

    public bool TryFind(string actorUri, out ActorActivation activation)
    {
        return _activations.TryGetValue(actorUri, out activation!);
    }

    public IReadOnlyCollection<ActorActivation> Activations => (IReadOnlyCollection<ActorActivation>)_activations.Values;

    /// <summary>
    ///     The number of actors whose state is held in memory right now
    /// </summary>
    public int LoadedCount => _activations.Values.Count(x => x.IsLoaded);

    /// <summary>
    ///     Forget every actor of this slot. Called when the slot stops here, after its listener has drained
    /// </summary>
    public void DropAll()
    {
        Interlocked.Increment(ref _generation);
        Reminders.Clear();
        foreach (var pair in _activations.ToArray())
        {
            pair.Value.Drop();
            _activations.TryRemove(pair);
        }
    }

    /// <summary>
    ///     Forget one actor if it is idle: nothing queued, not running and, unless <paramref name="evenIfLoaded" />,
    ///     nothing in memory. A paused actor is kept unless <paramref name="evenIfPaused" />, because its pause lives on
    ///     its activation
    /// </summary>
    public bool TryRemoveIdle(ActorActivation activation, bool evenIfLoaded, bool evenIfPaused = false)
    {
        if (!activation.TryDropIfIdle(evenIfLoaded, evenIfPaused)) return false;

        _activations.TryRemove(new KeyValuePair<string, ActorActivation>(activation.ActorUri, activation));
        return true;
    }

    /// <summary>
    ///     GH-6957. Passivate one idle actor that is held in memory: drop it as <see cref="TryRemoveIdle" /> does, then
    ///     run <paramref name="afterDropped" />. An actor whose type has an <c>OnPassivating</c> method is passivated in
    ///     a turn of its own instead: the method runs on the copy that was in memory, then
    ///     <paramref name="afterDropped" />, and a message that arrived meanwhile is handled after both. False when the
    ///     actor turned out to be busy and stays as it is
    /// </summary>
    public async ValueTask<bool> TryPassivateIdleAsync(ActorActivation activation, Func<Task> afterDropped,
        CancellationToken token)
    {
        if (Actors is not { } actors || !actors.HasOnPassivating(activation.Alias))
        {
            if (!TryRemoveIdle(activation, true)) return false;

            await afterDropped().ConfigureAwait(false);
            return true;
        }

        switch (activation.TryBeginPassivating(out var instance))
        {
            case ActorPassivation.Busy:
                return false;

            case ActorPassivation.Dropped:
                _activations.TryRemove(new KeyValuePair<string, ActorActivation>(activation.ActorUri, activation));
                await afterDropped().ConfigureAwait(false);
                return true;
        }

        try
        {
            await actors.RunOnPassivatingAsync(activation.ActorUri, instance, token).ConfigureAwait(false);
            await afterDropped().ConfigureAwait(false);
        }
        finally
        {
            if (activation.EndPassivating())
            {
                Mailbox?.RunResumed(activation);
            }
            else if (activation.IsDropped)
            {
                _activations.TryRemove(new KeyValuePair<string, ActorActivation>(activation.ActorUri, activation));
            }
        }

        return true;
    }

    /// <summary>
    ///     GH-6957. This node is giving the slot up in an orderly way, and its mailboxes have drained: run
    ///     <c>OnPassivating</c> on every copy still in memory that was activated, as many at a time as the slot runs
    ///     actors, before the slot is let go. Bounded by <c>DurabilitySettings.DrainTimeout</c> for the slot as a whole
    /// </summary>
    private async Task passivateForHandoverAsync(IWolverineRuntime runtime)
    {
        if (Actors is not { } actors || !actors.Types.Any(x => x.Topology == Topology && x.HasOnPassivating)) return;

        // Take() leaves nothing behind. A message that outlived the drain holds its own copy, which is not passivated
        var copies = _activations.Values
            .Where(x => actors.HasOnPassivating(x.Alias))
            .Select(x => (x.ActorUri, Instance: x.Take()))
            .Where(x => x.Instance is IActorCopy copy && copy.IsActivated())
            .ToArray();

        if (copies.Length == 0) return;

        using var cancellation = new CancellationTokenSource(runtime.Options.Durability.DrainTimeout);
        try
        {
            await Parallel.ForEachAsync(copies,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Topology.MaxConcurrentActorsPerSlot),
                    CancellationToken = cancellation.Token
                },
                (copy, token) => actors.RunOnPassivatingAsync(copy.ActorUri, copy.Instance, token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            runtime.Logger.LogWarning(
                "Actor slot {Slot} was given up before {Method} had run for all {Count} actor(s) it held in memory: the drain timeout of {Timeout} ran out",
                External.Uri, ActorLifecycleMethods.OnPassivating, copies.Length, runtime.Options.Durability.DrainTimeout);
        }
    }
}

/// <summary>
///     GH-6957. What <see cref="ActorActivation.TryBeginPassivating" /> found
/// </summary>
internal enum ActorPassivation
{
    /// <summary>The actor is running, has messages waiting or is paused, and stays as it is</summary>
    Busy,

    /// <summary>The actor was dropped at once: no copy in memory had been activated</summary>
    Dropped,

    /// <summary>The passivation holds the actor's turn, and its copy is handed out for <c>OnPassivating</c></summary>
    TookTheTurn
}

/// <summary>
///     GH-6255. One actor on the node that owns its slot: its mailbox, and the instance kept in memory between
///     messages. The instance is taken out by the generated handler code at the start of each message and only handed
///     back after the message succeeded, so a failure anywhere evicts it and the retry, or the next message, loads it
///     from storage again.
/// </summary>
internal sealed class ActorActivation : IActorActivation
{
    private readonly object _locker = new();
    private readonly Queue<(Envelope Envelope, long EnqueuedAt)> _mailbox = new();

    // GH-6942. Wolverine's own controls, served ahead of _mailbox when the control lane is on. Small, so a list
    private readonly List<(Envelope Envelope, long EnqueuedAt, ActorControlLane Lane)> _control = new();
    private Saga? _instance;
    private bool _running;
    private bool _dropped;

    public ActorActivation(ActorSlot slot, string actorUri)
    {
        Slot = slot;
        ActorUri = actorUri;
        Generation = slot.Generation;
        LastActivity = Slot.Clock.GetUtcNow();
    }

    public ActorSlot Slot { get; }
    public string ActorUri { get; }
    public int Generation { get; }

    public DateTimeOffset LastActivity { get; private set; }

    /// <summary>
    ///     GH-6256. Whether this node already recorded the actor in the registry since it activated it
    /// </summary>
    public bool IsRegistered { get; set; }

    /// <summary>
    ///     GH-6259. The latest progress of the actor's long-running step, if it ever ran one on this node
    /// </summary>
    public ActorProgress? Progress { get; set; }

    private ActorStep? _step;

    /// <summary>
    ///     GH-6259. Set by the generated code once the current message succeeded
    /// </summary>
    public bool MessageSucceeded { get; set; }

    public ActorStep BeginStep(Wolverine.Runtime.MessageContext context, CancellationToken cancellation)
    {
        // One step per run of the handler. GH-6454: a step still here is an earlier run of this same message that an
        // inline retry is running again. That run failed and is over, so it ends here, and the retry gets a step of its
        // own: a token its earlier timeout did not cancel, and its own decision on whether an interruption holds the
        // message
        ActorStep? previous;
        lock (_locker)
        {
            previous = _step;
            _step = null;
        }

        previous?.End(false, null);

        lock (_locker)
        {
            // GH-6452. The application's cancellation interrupts the step; the handler's token, cancelled otherwise only
            // by an explicit timeout on the handler, times it out
            return _step = new ActorStep(ActorUri, this, context.Envelope, context.Runtime,
                context.Runtime.Cancellation, cancellation);
        }
    }

    /// <summary>
    ///     GH-6452. This node gave the actor's slot up while its long-running step still runs: interrupt the step. False
    ///     when nothing is running
    /// </summary>
    public bool InterruptStep()
    {
        ActorStep? step;
        lock (_locker) step = _step;

        if (step == null) return false;
        step.Interrupt();
        return true;
    }

    /// <summary>
    ///     GH-6454. Whether the message running now ran a long-running step that was interrupted, so the runtime must not
    ///     complete it however its handler returned
    /// </summary>
    public bool HoldsInterruptedStep()
    {
        ActorStep? step;
        lock (_locker) step = _step;

        return step?.HoldsMessage() ?? false;
    }

    /// <summary>
    ///     Called just before the actor's transaction commits: throws when the message's long-running step was interrupted
    ///     (GH-6454) or ran past its handler's explicit timeout (GH-6470), so nothing it did is committed
    /// </summary>
    public void CheckStepBeforeCommit()
    {
        ActorStep? step;
        lock (_locker) step = _step;

        step?.CheckBeforeCommit();
    }

    /// <summary>
    ///     GH-6259. Cancel the running long-running step, from outside the mailbox. False when nothing is running
    /// </summary>
    public bool CancelStep()
    {
        ActorStep? step;
        lock (_locker) step = _step;

        if (step == null) return false;
        step.Cancel();
        return true;
    }

    /// <summary>
    ///     GH-6412. Whether the running long-running step, if any, has been asked to stop
    /// </summary>
    public bool IsStepCancellationRequested
    {
        get
        {
            lock (_locker) return _step?.IsCancellationRequested ?? false;
        }
    }

    /// <summary>
    ///     GH-6259. The message that may have run a long-running step finished
    /// </summary>
    public void EndMessage()
    {
        ActorStep? step;
        lock (_locker)
        {
            step = _step;
            _step = null;
        }

        step?.End(MessageSucceeded, null);
    }

    /// <summary>
    ///     Another writer saved this actor while this node had it, so the reminders its slot holds for it may not be the
    ///     stored ones any more. Set and read in the actor's own turn, which reads them again after the message
    /// </summary>
    public bool RemindersMayBeStale { get; set; }

    private long _stamp;

    /// <summary>
    ///     GH-6256. Moves on every message, so a load from outside the mailbox that started before a message can tell
    ///     it would put back an older copy
    /// </summary>
    public long Stamp => Interlocked.Read(ref _stamp);

    public bool IsDropped
    {
        get
        {
            lock (_locker) return _dropped;
        }
    }

    public bool IsLoaded
    {
        get
        {
            lock (_locker) return _instance != null;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_locker) return _running;
        }
    }

    public int QueueCount
    {
        get
        {
            lock (_locker) return _mailbox.Count + _control.Count;
        }
    }

    /// <summary>
    ///     Queue a message for this actor. True when the caller should start running the mailbox
    /// </summary>
    public ActorEnqueued Enqueue(Envelope envelope, out ActorAskRefusalNotice? refusal, out int depth)
    {
        var type = actorType;

        // GH-6942. One of Wolverine's own controls is told apart whether or not the control lane is on. The lane only
        // decides where a control waits: with it off, a control waits its turn in the mailbox, in arrival order
        var control = ActorControlLanes.Classify(envelope);
        var isControl = control != ActorControlLane.None;
        var lane = Slot.Actors?.Options.ControlLane == true ? control : ActorControlLane.None;

        lock (_locker)
        {
            refusal = null;
            depth = _mailbox.Count;
            if (_dropped) return ActorEnqueued.Dropped;

            var parkNow = false;
            if (lane == ActorControlLane.None)
            {
                // GH-6939 / 2.3. Checked under the lock the pause is set under, so an ask is either refused here or held
                // and then refused by the pause (TakeHeldAsks)
                if (_paused && ActorAskExtensions.IsAsk(envelope))
                {
                    refusal = askRefusal();
                    return ActorEnqueued.Refused;
                }

                // GH-6942. The bound counts only the application's messages that wait in the mailbox. Wolverine's own
                // controls are never turned away and never counted, with the control lane on or off: a control that
                // waits here, because the lane is off, takes no room from the messages
                if (!isControl && type?.MailboxLimit is { } limit && _mailbox.Count - _controlsInMailbox >= limit)
                {
                    if (type.MailboxOverflow != ActorMailboxOverflow.Park) return ActorEnqueued.Overflowed;
                    parkNow = !_paused;
                }

                _mailbox.Enqueue((envelope, System.Diagnostics.Stopwatch.GetTimestamp()));
                if (isControl) _controlsInMailbox++;
            }
            else
            {
                _control.Add((envelope, System.Diagnostics.Stopwatch.GetTimestamp(), lane));
            }

            Interlocked.Increment(ref _stamp);
            LastActivity = Slot.Clock.GetUtcNow();

            if (parkNow)
            {
                park($"Parked: its mailbox was full, holding {type!.MailboxLimit} message(s), its actor type's mailbox limit");
                return ActorEnqueued.Parked;
            }

            // GH-6339. Held, in order, until the actor is resumed. GH-6945: or until the slot has its database lock back
            if (_running || !hasRunnable) return ActorEnqueued.Queued;

            _running = true;
            return ActorEnqueued.Start;
        }
    }

    // GH-6942. How many of Wolverine's own controls wait in _mailbox, which is where they wait with the control lane
    // off. They are left out of the count the mailbox limit is checked against. Under _locker
    private int _controlsInMailbox;

    // GH-6942 / GH-6943. The actor type, for its mailbox limit and failure budget
    private ActorType? _actorType;
    private bool _actorTypeResolved;

    private ActorType? actorType
    {
        get
        {
            if (_actorTypeResolved) return _actorType;
            _actorType = Slot.Actors?.TypeForAlias(Alias);
            _actorTypeResolved = true;
            return _actorType;
        }
    }

    // Read under _locker. GH-6942: a paused actor still runs the controls that work while it is paused
    private bool hasRunnable
    {
        get
        {
            if (Slot.IsFencedOut) return false;
            if (!_paused) return _mailbox.Count > 0 || _control.Count > 0;
            return _control.Any(x => x.Lane == ActorControlLane.RunsWhilePaused);
        }
    }

    public bool TryDequeue(out Envelope envelope)
    {
        long enqueuedAt;
        lock (_locker)
        {
            // GH-6942. A control waits for the message that is running, not for the backlog
            var control = Slot.IsFencedOut
                ? -1
                : _paused
                    ? _control.FindIndex(x => x.Lane == ActorControlLane.RunsWhilePaused)
                    : _control.Count > 0 ? 0 : -1;

            if (control >= 0)
            {
                envelope = _control[control].Envelope;
                enqueuedAt = _control[control].EnqueuedAt;
                _control.RemoveAt(control);
            }
            else if (holding || !_mailbox.TryDequeue(out var queued))
            {
                envelope = null!;
                return false;
            }
            else
            {
                envelope = queued.Envelope;
                enqueuedAt = queued.EnqueuedAt;

                // GH-6942. A control that waited here, the control lane being off, has left the mailbox
                if (_controlsInMailbox > 0 && ActorControlLanes.Classify(envelope) != ActorControlLane.None)
                {
                    _controlsInMailbox--;
                }
            }

            // GH-6412. A message taken after a tenant purge is a new message for the actor, not one the purge caught
            _purgedWhileRunning = false;
        }

        // GH-6343. How long it waited behind this actor's other messages
        Slot.Metrics?.WaitedInMailbox(Alias, enqueuedAt);
        return true;
    }

    // GH-6339. Held still by IActorRegistry.PauseAsync()
    private bool _paused;

    // GH-6945. Paused, or the slot lost the database lock that fences its owner. Read under _locker
    private bool holding => _paused || Slot.IsFencedOut;

    /// <summary>
    ///     GH-6945. Whether the mailbox is held: the actor is paused, or its slot is without its database lock
    /// </summary>
    public bool IsHolding
    {
        get
        {
            lock (_locker) return holding;
        }
    }

    /// <summary>
    ///     GH-6945. The slot has its database lock back. True when messages were held and the caller must start the
    ///     mailbox runner
    /// </summary>
    public bool TryRunHeld()
    {
        lock (_locker)
        {
            if (_dropped || _running || !hasRunnable) return false;

            _running = true;
            return true;
        }
    }

    // GH-7105. The message that was put back during the run that is ending, which the mailbox must not count as finished
    private Envelope? _wentBack;

    /// <summary>
    ///     GH-7105. Put a message that was taken from the mailbox back in front of it, ahead of everything that arrived since.
    ///     False when this activation was dropped, and nothing will run its mailbox again
    /// </summary>
    public bool PutBack(Envelope envelope)
    {
        lock (_locker)
        {
            if (_dropped) return false;

            var waiting = _mailbox.ToArray();
            _mailbox.Clear();
            _mailbox.Enqueue((envelope, System.Diagnostics.Stopwatch.GetTimestamp()));
            foreach (var queued in waiting) _mailbox.Enqueue(queued);

            // Whichever lane it came from, it waits in the mailbox now
            if (ActorControlLanes.Classify(envelope) != ActorControlLane.None) _controlsInMailbox++;

            _wentBack = envelope;
            return true;
        }
    }

    /// <summary>GH-7105. Whether the message that just ran went back into the mailbox. Asked once, by the mailbox runner</summary>
    public bool WentBack(Envelope envelope)
    {
        lock (_locker)
        {
            var wentBack = ReferenceEquals(_wentBack, envelope);
            _wentBack = null;
            return wentBack;
        }
    }

    /// <summary>
    ///     GH-7105. A message that finds it was handled elsewhere is done, and a reminder that another node has fired is
    ///     dropped, in doubt or not
    /// </summary>
    public bool FailedOutOfTouch(Exception exception) =>
        Slot.IsOutOfTouch && exception is not DuplicateIncomingEnvelopeException &&
        !StaleActorReminderException.IsCauseOf(exception);

    // GH-6412. Set when the actor's tenant is purged, cleared when the next message is taken from the mailbox
    private bool _purgedWhileRunning;

    /// <summary>
    ///     GH-6412. The actor's tenant was purged after the message running now was taken from the mailbox. That message
    ///     may still commit, but it must not bring back the reminders the purge forgot
    /// </summary>
    public bool PurgedWhileRunning
    {
        get
        {
            lock (_locker) return _purgedWhileRunning;
        }
    }

    /// <summary>
    ///     GH-6412. Called by a tenant purge before it forgets the slot's reminders for the tenant
    /// </summary>
    public void MarkPurged()
    {
        lock (_locker) _purgedWhileRunning = true;
    }

    // GH-6939. What an ask to this paused actor is told
    private ActorAskRefusalNotice askRefusal() => _parked
        ? new ActorAskRefusalNotice(nameof(ActorAskRefusal.Parked), $"actor {ActorUri} is parked: {PausedReason}")
        : new ActorAskRefusalNotice(nameof(ActorAskRefusal.Paused),
            PausedReason == null ? $"actor {ActorUri} is paused" : $"actor {ActorUri} is paused: {PausedReason}");

    /// <summary>
    ///     GH-6939. A paused actor's held asks, taken out of its mailbox with the refusal they get. The other held
    ///     messages keep their order
    /// </summary>
    public (IReadOnlyList<Envelope> Asks, ActorAskRefusalNotice? Refusal) TakeHeldAsks()
    {
        lock (_locker)
        {
            if (!_paused || _mailbox.Count == 0) return ([], null);

            List<Envelope>? asks = null;
            var kept = new Queue<(Envelope Envelope, long EnqueuedAt)>(_mailbox.Count);
            while (_mailbox.TryDequeue(out var queued))
            {
                if (ActorAskExtensions.IsAsk(queued.Envelope))
                {
                    (asks ??= []).Add(queued.Envelope);
                }
                else
                {
                    kept.Enqueue(queued);
                }
            }

            while (kept.TryDequeue(out var queued)) _mailbox.Enqueue(queued);
            return (asks ?? (IReadOnlyList<Envelope>)[], askRefusal());
        }
    }

    /// <summary>
    ///     GH-6339. Whether the actor is paused: its mailbox is not dispatched
    /// </summary>
    public bool IsPaused
    {
        get
        {
            lock (_locker) return _paused;
        }
    }

    /// <summary>
    ///     GH-6339. Why the actor was paused, while it is
    /// </summary>
    public string? PausedReason { get; private set; }

    /// <summary>
    ///     GH-6339. Hold the mailbox still. A message already running carries on, and so does a long-running step. False
    ///     when this activation was dropped, and the actor's next message would get a new one (GH-6405)
    /// </summary>
    public bool Pause(string? reason)
    {
        lock (_locker)
        {
            if (_dropped) return false;

            _paused = true;
            PausedReason = reason;
            return true;
        }
    }

    // GH-6943. Parked by its failure budget or a full mailbox: a pause with a reason Wolverine wrote
    private bool _parked;

    /// <summary>GH-6943. Whether the actor is parked, which is a pause Wolverine made</summary>
    public bool IsParked
    {
        get
        {
            lock (_locker) return _parked;
        }
    }

    /// <summary>GH-6943. Park the actor. False when this activation was dropped meanwhile</summary>
    public bool Park(string reason)
    {
        lock (_locker)
        {
            if (_dropped) return false;
            park(reason);
            return true;
        }
    }

    // Under _locker
    private void park(string reason)
    {
        _paused = true;
        _parked = true;
        PausedReason = reason;
        _failures?.Clear();
    }

    // GH-6943. When this actor's recent final failures happened, while its type has a failure budget
    private Queue<DateTimeOffset>? _failures;

    /// <summary>
    ///     GH-6943. Charge one final failure to the actor's failure budget. True when that uses the budget up and the
    ///     actor must be parked
    /// </summary>
    public bool ChargeFailure(DateTimeOffset now, ActorFailureBudget budget)
    {
        lock (_locker)
        {
            if (_dropped || _paused) return false;

            _failures ??= new Queue<DateTimeOffset>();
            _failures.Enqueue(now);
            while (_failures.TryPeek(out var oldest) && oldest <= now - budget.Within) _failures.Dequeue();

            return _failures.Count >= budget.Failures;
        }
    }

    /// <summary>
    ///     GH-6339. Let the mailbox go again. True when messages were held and the caller must start the mailbox runner
    /// </summary>
    public bool Resume()
    {
        lock (_locker)
        {
            _paused = false;
            _parked = false;
            PausedReason = null;
            if (_dropped || _running || !hasRunnable) return false;

            _running = true;
            return true;
        }
    }

    /// <summary>
    ///     GH-6339. The slot is stopping: forget the messages a paused actor was holding, which were never acknowledged, so
    ///     the slot's next owner receives them again from the inbox. Returns how many there were
    /// </summary>
    public int AbandonHeld()
    {
        lock (_locker)
        {
            if (!holding || _running) return 0;

            var count = _mailbox.Count + _control.Count;
            _mailbox.Clear();
            _controlsInMailbox = 0;
            _control.Clear();
            return count;
        }
    }

    // GH-6343. Whether the actor's state is in memory between messages, which Take() does not change: an activation is
    // counted when this turns on
    private bool _resident;

    private void markResident()
    {
        if (_resident) return;
        _resident = true;
        Slot.Metrics?.Activated(Alias);

        // GH-6944. One more actor in memory may put the slot over its limit
        if (Slot.Topology.MaxLoadedActorsPerSlot != null) Slot.RequestLimitCheck();
    }

    /// <summary>
    ///     GH-6343. Whether the message running now runs a long-running step
    /// </summary>
    public bool HasRunningStep
    {
        get
        {
            lock (_locker) return _step != null;
        }
    }

    /// <summary>
    ///     Called by the mailbox runner when it stops. True when more arrived in the meantime and the runner must go
    ///     again
    /// </summary>
    public bool FinishRun()
    {
        lock (_locker)
        {
            if (hasRunnable) return true;
            _running = false;
            LastActivity = Slot.Clock.GetUtcNow();
            return false;
        }
    }

    /// <summary>
    ///     Hand the in-memory instance to the handler for one message, leaving nothing behind, so the copy can only
    ///     come back through <see cref="Retain" /> after the message succeeded
    /// </summary>
    public Saga? Take()
    {
        lock (_locker)
        {
            var instance = _instance;
            _instance = null;
            return instance;
        }
    }

    // GH-6258. The stream version an event-sourced actor held in _instance reflects, or 0
    private long _version;

    /// <summary>
    ///     GH-6258. Take the event-sourced actor held in memory, with the stream version it reflects, for the event
    ///     store's FetchForWriting in the actor's own message. Taking leaves nothing behind: the store writes the
    ///     instance back only after a successful commit
    /// </summary>
    public bool TryTakeEventSourced([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Saga? saga, out long version)
    {
        lock (_locker)
        {
            saga = _instance;
            version = _version;
            _instance = null;
            _version = 0;

            if (saga != null && version > 0) return true;

            saga = null;
            version = 0;
            return false;
        }
    }

    /// <summary>
    ///     GH-6258. Keep the event-sourced actor the event store wrote back after a successful commit, unless this
    ///     activation already holds a newer one
    /// </summary>
    public bool RetainEventSourced(Saga saga, long version)
    {
        lock (_locker)
        {
            // GH-6416. Nor one whose tenant was purged while this message ran
            if (_dropped || _purgedWhileRunning || Generation != Slot.Generation || version <= 0) return false;

            // GH-6945. A slot without its database lock keeps nothing in memory
            if (Slot.IsFencedOut) return false;

            // GH-6949. Under ReloadOnEveryMessage nothing is kept between messages
            if (Slot.Topology.ReloadOnEveryMessage) return false;
            if (_instance != null && _version > version) return false;

            _instance = saga;
            _version = version;
            LastActivity = Slot.Clock.GetUtcNow();
            markResident();
            return true;
        }
    }

    /// <summary>GH-6949. The copy kept in memory, without taking it, for the round-trip check</summary>
    public Saga? PeekInstance()
    {
        lock (_locker)
        {
            return _instance;
        }
    }

    /// <summary>
    ///     GH-7060. The event-sourced actor kept in memory, without taking it, and the stream version it reflects, for the
    ///     round-trip check. A store may keep a copy that reflects an earlier version than the stream's latest, and catch
    ///     it up at the next message's fetch
    /// </summary>
    public Saga? PeekEventSourced(out long version)
    {
        lock (_locker)
        {
            version = _version;
            return _instance;
        }
    }

    /// <summary>
    ///     Keep the instance after a message succeeded
    /// </summary>
    public void Retain(Saga saga)
    {
        lock (_locker)
        {
            // An activation from an earlier ownership of the slot, or one dropped since, must never be fed again. GH-6416:
            // nor one whose tenant was purged while this message ran
            if (_dropped || _purgedWhileRunning || Generation != Slot.Generation) return;

            // GH-6945. A slot without its database lock keeps nothing in memory. GH-6949: nor one under
            // ReloadOnEveryMessage, so the next message loads the actor from storage
            if (Slot.IsFencedOut || Slot.Topology.ReloadOnEveryMessage) return;
            _instance = saga;
            LastActivity = Slot.Clock.GetUtcNow();
            markResident();
        }
    }

    /// <summary>
    ///     Load the instance from outside a message, as the eager load at slot start does. Never replaces a copy a
    ///     message already put here
    /// </summary>
    public bool TryPreload(Saga saga, long stamp)
    {
        lock (_locker)
        {
            if (_dropped || _instance != null || _running || Generation != Slot.Generation || Slot.IsFencedOut ||
                Slot.Topology.ReloadOnEveryMessage) return false;

            // A message arrived after the load began, and may already have changed the actor
            if (Interlocked.Read(ref _stamp) != stamp) return false;

            _instance = saga;
            markResident();
            return true;
        }
    }

    /// <summary>
    ///     The alias of the actor's type, from its identity
    /// </summary>
    public string Alias
    {
        get
        {
            var start = ActorIdentity.Scheme.Length + 3;
            var end = ActorUri.IndexOf('/', start);
            return end < 0 ? ActorUri[start..] : ActorUri[start..end];
        }
    }

    /// <summary>
    ///     Forget the instance kept in memory
    /// </summary>
    public void Evict()
    {
        lock (_locker)
        {
            _instance = null;
            _version = 0;
            _resident = false;
        }
    }

    public void Drop()
    {
        lock (_locker)
        {
            _dropped = true;
            _instance = null;
            _resident = false;
        }
    }

    /// <summary>
    ///     GH-6957. Start passivating an idle actor whose type has an <c>OnPassivating</c> method. When the copy in memory
    ///     was activated, the passivation takes the actor's turn, as a message would, and hands the copy out: a message
    ///     that arrives meanwhile waits in the mailbox until <see cref="EndPassivating" />. A copy that was never
    ///     activated has nothing to undo, and is dropped at once as <see cref="TryDropIfIdle" /> drops it
    /// </summary>
    public ActorPassivation TryBeginPassivating(out Saga? instance)
    {
        lock (_locker)
        {
            instance = null;
            if (_dropped) return ActorPassivation.Dropped;
            if (_running || _mailbox.Count > 0 || _control.Count > 0 || _paused) return ActorPassivation.Busy;

            if (_instance is not IActorCopy copy || !copy.IsActivated())
            {
                _dropped = true;
                _instance = null;
                _version = 0;
                _resident = false;
                return ActorPassivation.Dropped;
            }

            // The copy stays where it is until EndPassivating: the actor is in memory for as long as OnPassivating runs
            _running = true;
            instance = _instance;
            return ActorPassivation.TookTheTurn;
        }
    }

    /// <summary>
    ///     GH-6957. The actor's <c>OnPassivating</c> method is over. True when a message arrived while it ran: the
    ///     activation stays, the caller must start the mailbox runner, and that message loads the actor again. Otherwise
    ///     the activation is dropped, unless a pause that landed meanwhile holds it
    /// </summary>
    public bool EndPassivating()
    {
        lock (_locker)
        {
            // The next message for the actor records it as Active again
            IsRegistered = false;

            _instance = null;
            _version = 0;
            _resident = false;

            if (_dropped) return false;
            if (hasRunnable) return true;

            _running = false;
            LastActivity = Slot.Clock.GetUtcNow();
            if (!_paused && _mailbox.Count == 0 && _control.Count == 0) _dropped = true;
            return false;
        }
    }

    public bool TryDropIfIdle(bool evenIfLoaded, bool evenIfPaused = false)
    {
        lock (_locker)
        {
            if (_dropped) return true;
            if (_running || _mailbox.Count > 0 || _control.Count > 0) return false;

            // GH-6405. Checked under the lock: the passivation loop may have read the actor as not paused just before
            // the pause landed
            if (_paused && !evenIfPaused) return false;
            if (_instance != null && !evenIfLoaded) return false;

            _dropped = true;
            _instance = null;
            _resident = false;
            return true;
        }
    }
}
