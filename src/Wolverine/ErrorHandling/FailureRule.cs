using System.Collections;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;

namespace Wolverine.ErrorHandling;

public class FailureRule : IEnumerable<FailureSlot>
{
    private readonly List<FailureSlot> _slots = new();
    private IContinuationSource? _infiniteSource;
    private FailureSlot? _infiniteSlot;

    public FailureRule(IExceptionMatch match)
    {
        Match = match;
    }

    public FailureSlot this[int attempt] => _slots[attempt - 1];

    public IExceptionMatch Match { get; }
    /// <summary>
    /// The policy for every attempt after the numbered slots. Transports read this to recognise their own
    /// native policies, so it is always the source that was set, without any additional actions
    /// </summary>
    internal IContinuationSource? InfiniteSource
    {
        get => _infiniteSource;
        set
        {
            _infiniteSource = value;
            _infiniteSlot = value == null ? null : new FailureSlot(0, value);
        }
    }

    /// <summary>
    /// <see cref="InfiniteSource"/> together with any additional actions chained onto it
    /// </summary>
    internal FailureSlot? InfiniteSlot => _infiniteSlot;

    public IEnumerator<FailureSlot> GetEnumerator()
    {
        return _slots.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public bool TryCreateContinuation(Exception ex, Envelope env, out IContinuation continuation)
    {
        return TryCreateContinuation(ex, env, out continuation, out _);
    }

    /// <summary>
    /// GH-6681. The public TryCreateContinuation(),
    /// and also the description of what the continuation does for this attempt (the slot's description, such as a
    /// custom action's description), so a caller can log which rule ran
    /// </summary>
    internal bool TryCreateContinuation(Exception ex, Envelope env, out IContinuation continuation, out string description)
    {
        if (Match.Matches(ex))
        {
            if (env.Attempts == 0)
            {
                env.Attempts = 1;
            }

            var slot = _slots.FirstOrDefault(x => x.Attempt == env.Attempts);

            if (slot?.Build(ex, env) is { } fromSlot)
            {
                continuation = fromSlot;
                description = slot.Describe();
                return true;
            }

            if (_infiniteSlot?.Build(ex, env) is { } fromInfiniteSource)
            {
                continuation = fromInfiniteSource;
                description = _infiniteSlot.Describe();
                return true;
            }

            // GH-4079. Every source this rule could offer for this attempt *declined* the envelope, which is not
            // the same thing as the rule running out of attempts. Report the rule as unhandled so that
            // FailureRuleCollection moves on to the next rule -- otherwise a globally registered rule
            // that only speaks for one transport would swallow every user-configured policy behind it.
            // See IContinuationSource.Build.
            if (slot != null || InfiniteSource != null)
            {
                continuation = NullContinuation.Instance;
                description = string.Empty;
                return false;
            }

            // No slot for this attempt and no infinite source: this rule's attempts are exhausted.
            continuation = new MoveToErrorQueue(ex);
            description = "Move to error queue";
            return true;
        }

        continuation = NullContinuation.Instance;
        description = string.Empty;
        return false;
    }

    /// <summary>
    /// GH-4060. Does any attempt of this rule hand the message back to the listener for redelivery? Used by
    /// <see cref="Wolverine.Configuration.ListenerConfigurationValidator"/> to spot requeue policies configured
    /// against a listener that cannot redeliver anything.
    /// </summary>
    internal bool AnyRequeueContinuations()
    {
        return _slots.Any(slot => slot.Sources.Any(x => x is RequeueContinuation))
               || InfiniteSource is RequeueContinuation;
    }

    /// <summary>
    /// Does this rule pause the listener at any attempt? AndPauseProcessing() puts a
    /// <see cref="PauseListenerContinuation" /> at the top of a slot.
    /// </summary>
    internal bool AnyPauseContinuations()
    {
        return _slots.Any(slot => slot.Sources.Any(x => x is PauseListenerContinuation))
               || InfiniteSource is PauseListenerContinuation;
    }

    public FailureSlot AddSlot(IContinuationSource source)
    {
        var attempt = _slots.Count + 1;
        var slot = new FailureSlot(attempt, source);
        _slots.Add(slot);

        return slot;
    }

    public override string ToString()
    {
        var parts = new List<string>(_slots.Count + 1);

        foreach (var slot in _slots)
        {
            parts.Add($"attempt {slot.Attempt}: {slot.Describe()}");
        }

        if (InfiniteSource != null)
        {
            var prefix = _slots.Count > 0 ? "then repeat" : "repeat";
            parts.Add($"{prefix}: {_infiniteSlot!.Describe()}");
        }

        var actions = parts.Count > 0 ? string.Join("; ", parts) : "no action";
        return $"On {Match.Description} \u2014 {actions}";
    }
}