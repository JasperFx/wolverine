using JasperFx.Blocks;
using JasperFx.Core;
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
            var start = activation.Enqueue(item, out var dropped, out var refusal);
            if (dropped) continue;

            // GH-6939 / 2.3. An ask to a paused actor is refused at once and not kept
            if (refusal != null)
            {
                refuse(item, refusal);
                return;
            }

            if (start)
            {
                _ = Task.Run(() => runMailboxAsync(activation));
            }

            return;
        }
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
                // GH-6945. IsHolding: paused, or the slot is without its database lock
                while (processed < Fairness && !activation.IsHolding && activation.TryDequeue(out var envelope))
                {
                    processed++;
                    try
                    {
                        envelope.ActorActivation = activation;
                        activation.MessageSucceeded = false;
                        if (envelope.ActorReminderTick is { } reminder)
                        {
                            await executeReminderAsync(envelope, reminder).ConfigureAwait(false);
                        }
                        else
                        {
                            await _execute(envelope, CancellationToken.None).ConfigureAwait(false);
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

                        finishOne();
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
    private async Task executeReminderAsync(Envelope envelope, ActorReminder reminder)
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
            // GH-6410. On the application's clock, which the slot judges the retry by
            _slot.Reminders.Finished(reminder, _slot.Clock.GetUtcNow().Add(_reminderRetryDelay));
        }
    }

    // GH-6939. Answered with the refusal by the executor, out of the actor's mailbox: it never waits behind the actor
    private void refuse(Envelope envelope, ActorAskRefusalNotice refusal)
    {
        envelope.ActorAskRefusal = refusal;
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
    public void ReleasePermit() => _gate.Release();

    public Task TakePermitAsync() => _gate.WaitAsync();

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
        foreach (var activation in _slot.Activations)
        {
            var abandoned = activation.AbandonHeld();
            if (abandoned > 0) Interlocked.Add(ref _inFlight, -abandoned);
        }

        if (Volatile.Read(ref _inFlight) == 0)
        {
            _completion.TrySetResult();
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
