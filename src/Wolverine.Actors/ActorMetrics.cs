using System.Diagnostics;
using System.Diagnostics.Metrics;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-6343. The actor runtime's instruments, on Wolverine's own <see cref="Meter" />. Every tag is bounded by
///     configuration (alias, topology, slot, reminder name, passivation reason, step transition); the actor id and the
///     tenant are never metric tags. The gauges read what the slots already hold in memory when they are collected.
/// </summary>
internal sealed class ActorMetrics
{
    internal const string Idle = "idle";
    internal const string Requested = "requested";

    // GH-6944. Dropped by the slot's limit on loaded actors
    internal const string Limit = "limit";

    private readonly ActorRuntime _actors;
    private readonly string _source;
    private readonly Counter<int> _activations;
    private readonly Counter<int> _passivations;
    private readonly Counter<int> _completions;
    private readonly Counter<int> _loadFailures;
    private readonly Histogram<double> _mailboxWait;
    private readonly Counter<int> _remindersFired;
    private readonly Histogram<double> _reminderLateness;
    private readonly Counter<int> _stepsEnded;
    private readonly Histogram<int> _depthAtEnqueue;
    private readonly Counter<int> _overflows;
    private readonly Counter<int> _deep;
    private readonly Counter<int> _parked;

    internal const string ParkedForFailures = "failures";
    internal const string ParkedForFullMailbox = "mailbox";

    public ActorMetrics(ActorRuntime actors, Meter meter, string source)
    {
        _actors = actors;
        _source = source;

        meter.CreateObservableGauge(MetricsConstants.ActorsLoaded, observeLoaded, MetricsConstants.Actors,
            "The actors held in memory on this node, by actor type and slot topology");
        meter.CreateObservableGauge(MetricsConstants.ActorMailboxDepth, observeMailboxDepth, MetricsConstants.Messages,
            "The messages waiting in the actors' mailboxes of each slot this node owns");
        meter.CreateObservableGauge(MetricsConstants.ActorStepsRunning, observeStepsRunning, MetricsConstants.Steps,
            "The long-running steps running on this node, by actor type");

        _activations = meter.CreateCounter<int>(MetricsConstants.ActorActivations, MetricsConstants.Actors,
            "Actors brought into memory on this node");
        _passivations = meter.CreateCounter<int>(MetricsConstants.ActorPassivations, MetricsConstants.Actors,
            "Actors dropped from memory while staying registered, because they sat idle or were asked to");
        _completions = meter.CreateCounter<int>(MetricsConstants.ActorCompletions, MetricsConstants.Actors,
            "Actors that completed, or were stopped");
        _loadFailures = meter.CreateCounter<int>(MetricsConstants.ActorLoadFailures, MetricsConstants.Actors,
            "Actors that could not be loaded from storage when their slot started");
        _mailboxWait = meter.CreateHistogram<double>(MetricsConstants.ActorMailboxWait, MetricsConstants.Milliseconds,
            "How long a message waited in its actor's mailbox before the actor took it");
        _remindersFired = meter.CreateCounter<int>(MetricsConstants.ActorRemindersFired, MetricsConstants.Reminders,
            "Actor reminders delivered into their actor's mailbox");
        _reminderLateness = meter.CreateHistogram<double>(MetricsConstants.ActorReminderLateness,
            MetricsConstants.Milliseconds, "How long after it came due an actor reminder was delivered");
        _stepsEnded = meter.CreateCounter<int>(MetricsConstants.ActorStepsEnded, MetricsConstants.Steps,
            "Long-running steps that ended, by how they ended");

        // GH-6942 / GH-6943
        _depthAtEnqueue = meter.CreateHistogram<int>(MetricsConstants.ActorMailboxDepthAtEnqueue, MetricsConstants.Messages,
            "How many messages were already waiting in its actor's mailbox when a message arrived");
        _overflows = meter.CreateCounter<int>(MetricsConstants.ActorMailboxOverflows, MetricsConstants.Messages,
            "Messages that arrived at a full actor mailbox, by the overflow policy that took them");
        _deep = meter.CreateCounter<int>(MetricsConstants.ActorMailboxDeep, MetricsConstants.Actors,
            "Actor mailboxes that reached the deep-mailbox warning");
        _parked = meter.CreateCounter<int>(MetricsConstants.ActorsParked, MetricsConstants.Actors,
            "Actors parked by their failure budget or by a full mailbox");
    }

    private TagList tags(string alias)
    {
        return new TagList
        {
            { MetricsConstants.ActorAliasKey, alias },
            { MetricsConstants.SourceKey, _source }
        };
    }

    public void Activated(string alias)
    {
        if (_activations.Enabled) _activations.Add(1, tags(alias));
    }

    public void Passivated(string alias, string reason)
    {
        if (!_passivations.Enabled) return;

        var list = tags(alias);
        list.Add(MetricsConstants.ActorPassivationReasonKey, reason);
        _passivations.Add(1, list);
    }

    public void Completed(string alias)
    {
        if (_completions.Enabled) _completions.Add(1, tags(alias));
    }

    public void LoadFailed(string alias, Exception exception)
    {
        if (!_loadFailures.Enabled) return;

        var list = tags(alias);
        list.Add(MetricsConstants.ExceptionType, exception.GetType().FullName);
        _loadFailures.Add(1, list);
    }

    public void DepthAtEnqueue(string alias, int depth)
    {
        if (_depthAtEnqueue.Enabled) _depthAtEnqueue.Record(depth, tags(alias));
    }

    public void Overflowed(string alias, ActorMailboxOverflow overflow)
    {
        if (!_overflows.Enabled) return;
        var list = tags(alias);
        list.Add(MetricsConstants.ActorMailboxOverflowKey, overflow.ToString());
        _overflows.Add(1, list);
    }

    public void MailboxDeep(string alias)
    {
        if (_deep.Enabled) _deep.Add(1, tags(alias));
    }

    public void Parked(string alias, string reason)
    {
        if (!_parked.Enabled) return;
        var list = tags(alias);
        list.Add(MetricsConstants.ActorParkReasonKey, reason);
        _parked.Add(1, list);
    }

    public void WaitedInMailbox(string alias, long enqueuedAt)
    {
        if (_mailboxWait.Enabled)
        {
            _mailboxWait.Record(Stopwatch.GetElapsedTime(enqueuedAt).TotalMilliseconds, tags(alias));
        }
    }

    public void ReminderFired(ActorReminder reminder, DateTimeOffset dueAt, DateTimeOffset now)
    {
        if (!_remindersFired.Enabled && !_reminderLateness.Enabled) return;

        var list = tags(reminder.Alias);
        list.Add(MetricsConstants.ActorReminderKey, reminder.Name);

        if (_remindersFired.Enabled) _remindersFired.Add(1, list);
        if (_reminderLateness.Enabled) _reminderLateness.Record(Math.Max(0, (now - dueAt).TotalMilliseconds), list);
    }

    public void StepEnded(string alias, ActorProgressTransition transition)
    {
        if (!_stepsEnded.Enabled) return;

        var list = tags(alias);
        list.Add(MetricsConstants.ActorStepTransitionKey, transition.ToString());
        _stepsEnded.Add(1, list);
    }

    private IEnumerable<Measurement<int>> observeLoaded()
    {
        foreach (var topology in _actors.Topologies)
        {
            var counts = new Dictionary<string, int>();
            foreach (var slot in topology.Slots)
            {
                foreach (var activation in slot.Activations)
                {
                    if (!activation.IsLoaded) continue;
                    counts[activation.Alias] = counts.GetValueOrDefault(activation.Alias) + 1;
                }
            }

            // Every actor type on the topology reports, so a type with nothing loaded reads as zero rather than missing
            foreach (var type in _actors.Types.Where(x => x.Topology == topology))
            {
                var list = tags(type.Alias);
                list.Add(MetricsConstants.ActorTopologyKey, topology.Name);
                yield return new Measurement<int>(counts.GetValueOrDefault(type.Alias), list);
            }
        }
    }

    private IEnumerable<Measurement<int>> observeMailboxDepth()
    {
        foreach (var topology in _actors.Topologies)
        {
            foreach (var slot in topology.Slots)
            {
                if (!slot.IsOwned) continue;

                var depth = slot.Activations.Sum(x => x.QueueCount);
                yield return new Measurement<int>(depth, new TagList
                {
                    { MetricsConstants.ActorTopologyKey, topology.Name },
                    { MetricsConstants.ActorSlotKey, slot.Index },
                    { MetricsConstants.SourceKey, _source }
                });
            }
        }
    }

    private IEnumerable<Measurement<int>> observeStepsRunning()
    {
        var counts = new Dictionary<string, int>();
        foreach (var slot in _actors.AllSlots())
        {
            foreach (var activation in slot.Activations)
            {
                if (activation.HasRunningStep) counts[activation.Alias] = counts.GetValueOrDefault(activation.Alias) + 1;
            }
        }

        foreach (var type in _actors.Types)
        {
            yield return new Measurement<int>(counts.GetValueOrDefault(type.Alias), tags(type.Alias));
        }
    }
}
