using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;

namespace Wolverine.Actors;

/// <summary>
///     GH-7094. The reports of one long-running step on their way to the application's
///     <see cref="IActorProgressObserver" />s. Each observer has a line of its own and is told one report at a time, so it
///     hears them in the order the step made them, and a slow observer holds up neither the step nor another observer.
///     Built by a step only when there is an observer, and gone once the step has ended and its reports are delivered
/// </summary>
internal sealed class ActorProgressQueue
{
    private readonly ActorProgressLine[] _lines;

    public ActorProgressQueue(string actorUri, IReadOnlyList<IActorProgressObserver> observers, ILogger logger)
    {
        ActorUri = actorUri;
        _lines = observers.Select(x => new ActorProgressLine(x, logger)).ToArray();
    }

    public string ActorUri { get; }

    /// <summary>
    ///     Never waits for an observer. The caller decides the order, so it calls this under the lock it makes its reports
    ///     under
    /// </summary>
    public void Enqueue(ActorProgress progress)
    {
        foreach (var line in _lines) line.Enqueue(progress);
    }

    /// <summary>
    ///     Completes once every report made so far was delivered. Never fails
    /// </summary>
    public Task Delivery => Task.WhenAll(_lines.Select(x => x.Delivery));

    /// <summary>
    ///     Give up on the observers that are still busy: whatever waits for them is dropped. The names of those observers
    /// </summary>
    public string[] Abandon() => _lines.Where(x => x.Abandon()).Select(x => x.ObserverName).ToArray();
}

/// <summary>
///     GH-7094. What one observer has yet to hear about one step
/// </summary>
internal sealed class ActorProgressLine(IActorProgressObserver observer, ILogger logger)
{
    private readonly object _locker = new();

    // Never more than three: the start, the latest progress and the end
    private readonly List<ActorProgress> _waiting = new(3);
    private Task _delivery = Task.CompletedTask;
    private bool _delivering;
    private bool _abandoned;

    public string ObserverName => observer.GetType().FullNameInCode();

    public Task Delivery
    {
        get
        {
#pragma warning disable VSTHRD003 // Runs on the thread pool and takes no lock of its caller's
            lock (_locker) return _delivery;
#pragma warning restore VSTHRD003
        }
    }

    public void Enqueue(ActorProgress progress)
    {
        lock (_locker)
        {
            if (_abandoned) return;

            // Progress still waiting is out of date once there is a later report of it, which carries everything it said
            // (the counts are totals). The start and the end of a step are never replaced
            if (progress.Transition == ActorProgressTransition.Progressed &&
                _waiting is [.., { Transition: ActorProgressTransition.Progressed }])
            {
                _waiting[^1] = progress;
            }
            else
            {
                _waiting.Add(progress);
            }

            if (_delivering) return;
            _delivering = true;

            // Off the step's thread, so an observer that blocks does not hold the step up either
            _delivery = Task.Run(deliverAsync);
        }
    }

    public bool Abandon()
    {
        lock (_locker)
        {
            if (_abandoned || !_delivering) return false;

            _abandoned = true;
            _waiting.Clear();
            return true;
        }
    }

    private async Task deliverAsync()
    {
        while (true)
        {
            ActorProgress next;
            lock (_locker)
            {
                if (_waiting.Count == 0)
                {
                    _delivering = false;
                    return;
                }

                next = _waiting[0];
                _waiting.RemoveAt(0);
            }

            try
            {
                await observer.OnProgressAsync(next).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Actor progress observer {Observer} failed", ObserverName);
            }
        }
    }
}

/// <summary>
///     GH-7094. The steps that have ended while an observer still had reports of theirs to hear. Nothing waits for them but
///     the application stopping, and neither that wait nor how long they are kept is without a limit
/// </summary>
internal sealed class ActorProgressDeliveries(ILogger logger, TimeSpan limit)
{
    /// <summary>How long after its end a step's reports are kept for a slow observer</summary>
    internal static readonly TimeSpan AfterTheStep = 1.Minutes();

    /// <summary>
    ///     The most that a stopping application waits, for all steps together. Less when its
    ///     <see cref="DurabilitySettings.DrainTimeout" /> is shorter
    /// </summary>
    internal static readonly TimeSpan WhenStopping = 5.Seconds();

    private readonly ConcurrentDictionary<ActorProgressQueue, bool> _undelivered = new();

    internal int Count => _undelivered.Count;

    /// <summary>
    ///     The step ended and made its last report. Returns right away
    /// </summary>
    public void StepEnded(ActorProgressQueue reports)
    {
        var delivery = reports.Delivery;
        if (delivery.IsCompleted) return;

        _undelivered[reports] = true;
        _ = letGoAsync(reports, delivery);
    }

    private async Task letGoAsync(ActorProgressQueue reports, Task delivery)
    {
        try
        {
            await delivery.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            abandon(reports, limit);
        }
        finally
        {
            _undelivered.TryRemove(reports, out _);
        }
    }

    /// <summary>
    ///     The application is stopping: give the observers a last chance to hear how the steps ended
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        var undelivered = _undelivered.Keys.ToArray();
        if (undelivered.Length == 0) return;

        try
        {
            await Task.WhenAll(undelivered.Select(x => x.Delivery)).WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            foreach (var reports in undelivered) abandon(reports, timeout);
        }
    }

    private void abandon(ActorProgressQueue reports, TimeSpan waited)
    {
        foreach (var observer in reports.Abandon())
        {
            logger.LogWarning(
                "Actor progress observer {Observer} was still busy {Waited} after the long-running step of actor {Actor} ended, so the reports it had not heard are dropped",
                observer, waited, reports.ActorUri);
        }
    }
}
