using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. The execution block of an actor slot's listener. Instead of global partitioning's fixed lanes, where
///     unrelated groups that hash to the same lane wait on each other, every actor gets its own mailbox keyed by
///     <see cref="Envelope.ActorId" />. Each mailbox runs strictly in order, different actors run independently, and
///     a per-slot cap limits how many actors run at the same time.
/// </summary>
internal sealed class ActorMailboxBlock : BlockBase<Envelope>
{
    // How many messages one actor processes before giving its turn back, so a busy actor cannot hold a place under
    // the per-slot cap forever while other actors wait
    internal const int Fairness = 16;

    private readonly ActorSlot _slot;
    private readonly Func<Envelope, CancellationToken, Task> _execute;
    private readonly IHandlerPipeline _pipeline;
    private readonly ActorReminderChannel _reminderChannel;
    private readonly TimeSpan _reminderRetryDelay;
    private readonly SemaphoreSlim _gate;
    private readonly Block<Envelope> _unaddressed;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _inFlight;
    private volatile bool _completed;
    private Action<Envelope, Exception> _onError = (_, _) => { };

    public ActorMailboxBlock(ActorSlot slot, int maxConcurrentActors, int boundedCapacity,
        Func<Envelope, CancellationToken, Task> execute, IHandlerPipeline pipeline, TimeSpan reminderRetryDelay)
    {
        _slot = slot;
        _execute = execute;
        _pipeline = pipeline;
        _reminderChannel = new ActorReminderChannel(pipeline);
        _reminderRetryDelay = reminderRetryDelay;
        slot.Mailbox = this;
        _gate = new SemaphoreSlim(Math.Max(1, maxConcurrentActors));

        // A message with no actor id is not for any actor. It still runs, one at a time, and never waits behind an
        // actor's mailbox
        _unaddressed = new Block<Envelope>(1, boundedCapacity, execute);
    }

    public override Action<Envelope, Exception> OnError
    {
        get => _onError;
        set
        {
            _onError = value;
            _unaddressed.OnError = value;
        }
    }

    public override uint Count => (uint)Math.Max(0, Volatile.Read(ref _inFlight)) + _unaddressed.Count;

    public override ValueTask PostAsync(Envelope item)
    {
        Post(item);
        return ValueTask.CompletedTask;
    }

    public override void Post(Envelope item)
    {
        var actorId = item.ActorId;
        if (actorId.IsEmpty())
        {
            _unaddressed.Post(item);
            return;
        }

        // A completed block drops what it is given, exactly as a completed Block does. The durable receiver keeps the
        // inbox row and hands it back when it drains
        if (_completed) return;

        Interlocked.Increment(ref _inFlight);

        while (true)
        {
            var activation = _slot.Activate(actorId!);
            var outcome = activation.Enqueue(item, out var refusal, out var depth);
            switch (outcome)
            {
                case ActorEnqueued.Dropped:
                    continue;

                // GH-6939 / 2.3. An ask to a paused or parked actor is refused at once and not kept
                case ActorEnqueued.Refused:
                    refuse(item, refusal!);
                    return;

                // GH-6942. Over the actor's mailbox limit: dead-lettered or discarded at once, so it never counts toward
                // the slot's buffering limit
                case ActorEnqueued.Overflowed:
                    overflow(item, activation);
                    return;
            }

            afterEnqueued(activation, depth);

            if (outcome == ActorEnqueued.Parked)
            {
                RefuseHeldAsks(activation);
                _slot.Actors?.ParkInBackground(activation, ActorMetrics.ParkedForFullMailbox, null);
            }
            else if (outcome == ActorEnqueued.Start)
            {
                _ = Task.Run(() => runMailboxAsync(activation));
            }

            return;
        }
    }

    // GH-6942. The depth this message found, and the warning when a mailbox gets deep
    private void afterEnqueued(ActorActivation activation, int depth)
    {
        _slot.Metrics?.DepthAtEnqueue(activation.Alias, depth);

        if (_slot.Actors?.Options.DeepMailboxWarning is { } warning && depth + 1 == warning)
        {
            _slot.Metrics?.MailboxDeep(activation.Alias);
            _slot.Actors.Runtime.Logger.LogWarning(
                "The mailbox of actor {Actor} holds {Depth} waiting messages, the deep-mailbox warning of the actors' settings",
                activation.ActorUri, depth + 1);
        }

        // GH-6942. Back pressure from a slot is about to pause its listener: say which actors hold the most messages
        var maximum = _slot.External.BufferingLimits.Maximum;
        var inFlight = Volatile.Read(ref _inFlight);
        if (inFlight == maximum)
        {
            var deepest = _slot.Activations.Select(x => (x.ActorUri, Depth: x.QueueCount))
                .Where(x => x.Depth > 0).OrderByDescending(x => x.Depth).Take(3)
                .Select(x => $"{x.ActorUri} ({x.Depth})");
            _slot.Actors?.Runtime.Logger.LogWarning(
                "Actor slot {Slot} holds {InFlight} messages, its listener's buffering limit, so back pressure pauses the listener. The actors holding the most messages: {Deepest}",
                _slot.External.Uri, inFlight, string.Join(", ", deepest));
        }
    }

    private void overflow(Envelope envelope, ActorActivation activation)
    {
        var type = _slot.Actors?.TypeForAlias(activation.Alias);
        var policy = type?.MailboxOverflow ?? ActorMailboxOverflow.DeadLetter;
        envelope.ActorMailboxOverflow = new ActorMailboxFullException(activation.ActorUri, type?.MailboxLimit ?? 0);
        envelope.ActorMailboxOverflowDiscards = policy == ActorMailboxOverflow.Discard;

        _slot.Metrics?.Overflowed(activation.Alias, policy);
        _slot.Actors?.Runtime.Logger.LogWarning(
            "The mailbox of actor {Actor} was full ({Limit} message(s)), so {MessageType} {EnvelopeId} was {Outcome}",
            activation.ActorUri, type?.MailboxLimit, envelope.MessageType, envelope.Id,
            policy == ActorMailboxOverflow.Discard ? "discarded" : "dead-lettered");

        runOutOfBand(envelope);
    }

    private async Task runMailboxAsync(ActorActivation activation)
    {
        // GH-6339. The slot's paused actors are marked paused before anything is dispatched after a handover
        await _slot.PausesLoaded.ConfigureAwait(false);

        while (true)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var processed = 0;
                // GH-6945. TryDequeue holds a paused actor, or a slot without its database lock. GH-6942: apart from the
                // controls that run while an actor is paused
                while (processed < Fairness && activation.TryDequeue(out var envelope))
                {
                    processed++;

                    // GH-7061. A place in the node's budget of actor messages at once, which is sized from the
                    // connection pool: over it, the message waits here instead of failing for want of a connection
                    var budget = messageBudget;
                    await budget.TakeAsync().ConfigureAwait(false);

                    // GH-7105. The node may have been frozen while the message waited for its place
                    if (_slot.IsOutOfTouch && activation.PutBack(envelope))
                    {
                        activation.WentBack(envelope);
                        budget.Give();
                        break;
                    }

                    try
                    {
                        envelope.ActorActivation = activation;
                        activation.MessageSucceeded = false;
                        if (envelope.ActorReminderTick is { } reminder)
                        {
                            await executeReminderAsync(activation, envelope, reminder).ConfigureAwait(false);
                        }
                        else
                        {
                            // GH-7088. In the actor's own turn, so of two replies with one token only the first runs
                            if (_slot.Actors is { } actors && ActorReplyTokens.IsTokenReply(envelope))
                            {
                                await ActorReplyTokens.RefuseUnlessPendingAsync(actors, envelope).ConfigureAwait(false);
                            }

                            try
                            {
                                await _execute(envelope, CancellationToken.None).ConfigureAwait(false);
                            }
                            finally
                            {
                                if (activation.RemindersMayBeStale)
                                {
                                    await refreshRemindersAsync(activation).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        try
                        {
                            _onError(envelope, e);
                        }
                        catch
                        {
                            // An escape here would stop this actor's mailbox for good
                        }
                    }
                    finally
                    {
                        // GH-6259. Ends any long-running step the message ran, and reports how it ended
                        try
                        {
                            activation.EndMessage();
                        }
                        catch (Exception e)
                        {
                            _onError(envelope, e);
                        }

                        // GH-6943. A message that ended for good counts against the actor's failure budget
                        if (envelope.ActorFinalFailure is { } failure) chargeFailure(activation, failure);

                        budget.Give();

                        // GH-7105. Back in the mailbox, it still counts as in flight
                        if (!activation.WentBack(envelope)) finishOne();
                    }
                }
            }
            finally
            {
                _gate.Release();
            }

            // More arrived while this ran, or the fairness limit was reached: go to the back of the line for the gate
            if (!activation.FinishRun())
            {
                // GH-6339. Paused while its last message ran, after the slot began to stop: let the drain finish
                if (_completed)
                {
                    var abandoned = activation.AbandonHeld();
                    if (abandoned > 0 && Interlocked.Add(ref _inFlight, -abandoned) == 0)
                    {
                        _completion.TrySetResult();
                    }
                }

                return;
            }

            await Task.Yield();
        }
    }

    // GH-6257. A reminder's envelope never touched the inbox, so it runs straight through the pipeline with nothing to
    // acknowledge. A failure leaves the reminder as it was, and it is delivered again after the retry delay
    private async Task executeReminderAsync(ActorActivation activation, Envelope envelope, ActorReminder reminder)
    {
        // GH-6333. Cancelled, replaced or purged while its tick waited here: running it now would load the actor and
        // write the reminder's next occurrence back
        if (!_slot.Reminders.IsCurrent(reminder)) return;

        try
        {
            await _pipeline.InvokeAsync(envelope, _reminderChannel).ConfigureAwait(false);
        }
        finally
        {
            // It did not move on: its message failed, or another node has fired it, or completed the actor
            if (activation.RemindersMayBeStale || _slot.Reminders.IsCurrent(reminder))
            {
                await refreshRemindersAsync(activation).ConfigureAwait(false);
            }

            // GH-6410. On the application's clock, which the slot judges the retry by
            _slot.Reminders.Finished(reminder, _slot.Clock.GetUtcNow().Add(_reminderRetryDelay));
        }
    }

    // The slot reads its reminders when it starts, and its own messages keep them current. Another node that owned the slot
    // for a short time as well may have changed them meanwhile: after a version conflict, and after a delivered reminder
    // that did not move on, they are read again here, in the actor's own turn. That covers a reminder the other node
    // fired, one it scheduled, and the reminders of an actor it completed
    private async ValueTask refreshRemindersAsync(ActorActivation activation)
    {
        if (_slot.Actors is not { } actors) return;

        activation.RemindersMayBeStale = !await actors.RefreshRemindersAsync(_slot, activation.ActorUri,
            () => activation.Generation == _slot.Generation && !activation.PurgedWhileRunning,
            actors.Runtime.Cancellation).ConfigureAwait(false);
    }

    // GH-6939. Answered with the refusal by the executor, out of the actor's mailbox: it never waits behind the actor
    private void refuse(Envelope envelope, ActorAskRefusalNotice refusal)
    {
        envelope.ActorAskRefusal = refusal;
        runOutOfBand(envelope);
    }

    // GH-6939 / GH-6942. Through the pipeline, so the inbox row and the tracking are settled as for any message, but
    // without waiting in the actor's mailbox
    private void runOutOfBand(Envelope envelope)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _execute(envelope, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                try
                {
                    _onError(envelope, e);
                }
                catch
                {
                    // Nothing may escape here
                }
            }
            finally
            {
                finishOne();
            }
        });
    }

    private void chargeFailure(ActorActivation activation, Exception failure)
    {
        var actors = _slot.Actors;
        if (actors?.TypeForAlias(activation.Alias)?.FailureBudget is not { } budget) return;

        if (activation.ChargeFailure(_slot.Clock.GetUtcNow(), budget))
        {
            var reason = $"Parked after {budget}; the last failure: {failure.GetType().Name}: {failure.Message}";
            if (activation.Park(reason))
            {
                RefuseHeldAsks(activation);
                actors.ParkInBackground(activation, ActorMetrics.ParkedForFailures, failure);
            }
        }
    }

    /// <summary>
    ///     GH-6939. Refuse the asks an actor held when it was paused: the caller is told at once, and they do not run after
    ///     the resume
    /// </summary>
    public void RefuseHeldAsks(ActorActivation activation)
    {
        var (asks, refusal) = activation.TakeHeldAsks();
        foreach (var ask in asks) refuse(ask, refusal!);
    }

    /// <summary>
    ///     GH-6939 / 2.4. A handler that waits on an ask gives its permit under the slot's
    ///     <see cref="ActorTopology.MaxConcurrentActorsPerSlot" /> back for the wait, and takes one again before it
    ///     carries on (<see cref="TakePermitAsync" />)
    /// </summary>
    public void ReleasePermit()
    {
        // GH-7061. And its place in the node's budget, so an actor it asks on this node can run
        messageBudget.Give();
        _gate.Release();
    }

    public async Task TakePermitAsync()
    {
        // The same order as a mailbox takes them: the slot's permit, then the node's place
        await _gate.WaitAsync().ConfigureAwait(false);
        await messageBudget.TakeAsync().ConfigureAwait(false);
    }

    // GH-7061. The node's budget of actor messages at once, from the actor runtime once the slot belongs to one
    private ActorMessageBudget messageBudget => _slot.Actors?.MessageBudget ?? ActorMessageBudget.Unlimited;

    /// <summary>
    ///     GH-6339. Start the mailbox of an actor that was resumed with messages held
    /// </summary>
    public void RunResumed(ActorActivation activation)
    {
        _ = Task.Run(() => runMailboxAsync(activation));
    }

    /// <summary>
    ///     GH-6257. Deliver a reminder that came due into its actor's mailbox. False once the block has completed, when
    ///     the slot is stopping
    /// </summary>
    public bool PostReminder(Envelope envelope)
    {
        if (_completed || envelope.ActorId.IsEmpty()) return false;
        Post(envelope);
        return true;
    }

    private void finishOne()
    {
        if (Interlocked.Decrement(ref _inFlight) == 0 && _completed)
        {
            _completion.TrySetResult();
        }
    }

    public override void Complete()
    {
        _completed = true;
        _unaddressed.Complete();

        // GH-6339. A paused actor's held messages would never finish, so the drain would wait out its timeout. They were
        // never acknowledged, and the slot's next owner receives them again from the inbox
        AbandonHeld();

        if (Volatile.Read(ref _inFlight) == 0)
        {
            _completion.TrySetResult();
        }
    }

    /// <summary>
    ///     GH-6339. Forget the messages that paused or parked actors hold, and stop counting them. GH-7138: also when the
    ///     message storage was cleared, which took their inbox rows with it, before the slot forgets the actors themselves
    /// </summary>
    internal void AbandonHeld()
    {
        foreach (var activation in _slot.Activations)
        {
            var abandoned = activation.AbandonHeld();
            if (abandoned > 0 && Interlocked.Add(ref _inFlight, -abandoned) == 0 && _completed)
            {
                _completion.TrySetResult();
            }
        }
    }

    public override async Task WaitForCompletionAsync()
    {
        await _completion.Task.ConfigureAwait(false);
        await _unaddressed.WaitForCompletionAsync().ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        _completed = true;
        try
        {
            await _unaddressed.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Nothing may escape a dispose
        }
    }
}
