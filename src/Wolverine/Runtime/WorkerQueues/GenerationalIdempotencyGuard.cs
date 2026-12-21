using System.Diagnostics.Metrics;

namespace Wolverine.Runtime.WorkerQueues;

/// <summary>
/// GH-3710. The default <see cref="IIncomingIdempotencyGuard"/>: a <b>generational</b> set of recently seen
/// message ids.
///
/// <para>
/// Two hash sets per category are kept, a current generation and the previous one, and membership is checked
/// across both. Rotation -- previous is dropped, current becomes previous, a fresh current is started --
/// happens on whichever comes first of half the configured window elapsing or the tracked count reaching half
/// of <see cref="InMemoryIdempotencySettings.MaxTracked"/>. That is the whole eviction policy, and it is
/// deliberately cruder than an LRU: no per-entry timestamps, no per-entry bookkeeping, O(1) on every
/// operation, and a hard ceiling on memory. The price is that an id's lifetime is a range rather than a
/// number -- remembered for at least <c>Window / 2</c> and at most <c>Window</c>, and less than that under a
/// flood of unique ids, which is exactly the workload where bounded memory matters more than a precise
/// window.
/// </para>
///
/// <para>
/// In-flight ids are tracked separately from processed ids so that a duplicate arriving <i>while</i> the
/// original is still executing is dropped rather than queued up to run again. In-flight ids are generational
/// too, purely as a leak stop: every receiver path releases what it claims, but an id that somehow never
/// reaches a terminal still ages out instead of accumulating forever. The one exception is an in-flight id
/// that is holding duplicate deliveries (GH-5533): those deliveries are unsettled broker messages that only the
/// original's terminal will settle, so the entry is carried into the new generation rather than forgotten.
/// </para>
///
/// <para>
/// Locking is a plain <c>lock</c> rather than <c>ImHashMap</c> swap-on-write. This is not a per-dispatch
/// dictionary lookup on the hot path -- it runs once per broker delivery, alongside deserialization and a
/// network settle -- and a mutating set with a read-modify-write on every call is the shape a copy-on-write
/// trie is worst at.
/// </para>
/// </summary>
internal class GenerationalIdempotencyGuard : IIncomingIdempotencyGuard
{
    private readonly int _generationLimit;
    private readonly MessageIdentity _identity;
    private readonly object _locker = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _rotation;

    // GH-5533. The value is the list of duplicate deliveries held while the key is in flight, null (the
    // common case) when there are none. Held deliveries are deliberately unsettled, and are handed back to the
    // caller by MarkProcessed / Release so they settle with the original's outcome.
    private Dictionary<IdempotencyKey, List<Envelope>?> _currentInFlight = new();
    private HashSet<IdempotencyKey> _currentProcessed = new();
    private DateTimeOffset _nextRotation;
    private Dictionary<IdempotencyKey, List<Envelope>?> _previousInFlight = new();
    private HashSet<IdempotencyKey> _previousProcessed = new();

    // GH-4199. Instruments alongside plain counters, matching LeaseRenewalTracker: tests and a debugger read
    // the properties, OTel reads the instruments, and neither has to stand up the other.
    private readonly Counter<int>? _suppressedCounter;
    private readonly Counter<int>? _earlyRotationCounter;
    private readonly KeyValuePair<string, object?>[] _tags;

    public GenerationalIdempotencyGuard(InMemoryIdempotencySettings settings, MessageIdentity identity)
        // wall clock: kept for direct construction; Endpoint builds the guard on the application's clock (GH-6821)
        : this(settings, identity, () => DateTimeOffset.UtcNow)
    {
    }

    /// <param name="now">Seam for deterministic tests of the rotation policy. Production uses the system clock.</param>
    internal GenerationalIdempotencyGuard(InMemoryIdempotencySettings settings, MessageIdentity identity,
        Func<DateTimeOffset> now, Meter? meter = null, Uri? endpoint = null)
    {
        Settings = settings;
        _identity = identity;
        _now = now;

        _tags = endpoint == null
            ? []
            : [new KeyValuePair<string, object?>(MetricsConstants.MessageDestinationKey, endpoint.ToString())];

        if (meter != null)
        {
            _suppressedCounter = meter.CreateCounter<int>(MetricsConstants.DuplicatesSuppressed,
                MetricsConstants.Messages,
                "Number of duplicate deliveries dropped by the in-memory idempotency guard");
            // GH-6448: it counts rotations, not messages
            _earlyRotationCounter = meter.CreateCounter<int>(MetricsConstants.IdempotencyEarlyRotation,
                MetricsConstants.Rotations,
                "Number of generation rotations forced by the MaxTracked ceiling rather than by the window elapsing");
        }

        // Half the window, because an id has to survive BOTH generations to be forgotten -- rotating on the
        // full window would remember every id for up to twice as long as advertised.
        _rotation = TimeSpan.FromTicks(Math.Max(1, settings.Window.Ticks / 2));
        _generationLimit = Math.Max(1, settings.MaxTracked / 2);
        _nextRotation = now().Add(_rotation);
    }

    public InMemoryIdempotencySettings Settings { get; }

    /// <summary>
    /// GH-4199. How many duplicate deliveries this guard has dropped. The answer to "is my redelivery rate
    /// normal" -- NativeAckReceiver's own comment pointed at GH-3713 for this number, and GH-3713 closed as a
    /// flood reproduction rather than as a metric, so it was never actually produced.
    /// </summary>
    internal int DuplicatesSuppressed { get; private set; }

    /// <summary>
    /// GH-4199. How many times a generation rotated because the tracked count hit the ceiling rather than
    /// because the window elapsed. Non-zero means the effective suppression window is SHORTER than the
    /// configured one, which is the only way to tell a deployment that is silently evicting early from one
    /// that is not.
    /// </summary>
    internal int EarlyRotations { get; private set; }

    /// <summary>Number of ids currently remembered as processed, across both generations. Test seam.</summary>
    internal int TrackedCount
    {
        get
        {
            lock (_locker)
            {
                return _currentProcessed.Count + _previousProcessed.Count;
            }
        }
    }

    /// <summary>Number of ids currently claimed but not yet terminal, across both generations. Test seam.</summary>
    internal int InFlightCount
    {
        get
        {
            lock (_locker)
            {
                return _currentInFlight.Count + _previousInFlight.Count;
            }
        }
    }

    /// <summary>Number of duplicate deliveries currently held unsettled behind an in-flight original. Test seam.</summary>
    internal int HeldCount
    {
        get
        {
            lock (_locker)
            {
                return _currentInFlight.Values.Sum(x => x?.Count ?? 0) +
                       _previousInFlight.Values.Sum(x => x?.Count ?? 0);
            }
        }
    }

    public bool TryBeginProcessing(Envelope envelope)
    {
        return Claim(envelope, false) == IdempotencyClaim.Claimed;
    }

    public IdempotencyClaim Claim(Envelope envelope, bool holdIfInFlight)
    {
        var key = IdempotencyKey.For(envelope, _identity);

        lock (_locker)
        {
            rotateIfNecessary();

            if (_currentInFlight.TryGetValue(key, out var held) ||
                _previousInFlight.TryGetValue(key, out held))
            {
                if (holdIfInFlight)
                {
                    // Store the list back into whichever generation owns the key; rotation carries a holding
                    // entry forward, so it is never dropped with these deliveries inside it.
                    if (held == null)
                    {
                        held = new List<Envelope>(1);
                        if (_currentInFlight.ContainsKey(key))
                        {
                            _currentInFlight[key] = held;
                        }
                        else
                        {
                            _previousInFlight[key] = held;
                        }
                    }

                    held.Add(envelope);
                }

                countSuppressed();
                return IdempotencyClaim.InFlight;
            }

            if (_currentProcessed.Contains(key) || _previousProcessed.Contains(key))
            {
                countSuppressed();
                return IdempotencyClaim.AlreadyProcessed;
            }

            _currentInFlight.Add(key, null);
            return IdempotencyClaim.Claimed;
        }
    }

    // GH-4199: counted here rather than at each caller's drop site so every receiver that uses a guard --
    // NativeAck, Inline, Buffered -- reports without having to remember to.
    private void countSuppressed()
    {
        DuplicatesSuppressed++;
        _suppressedCounter?.Add(1, _tags);
    }

    public IReadOnlyList<Envelope> MarkProcessed(Envelope envelope)
    {
        var key = IdempotencyKey.For(envelope, _identity);

        lock (_locker)
        {
            var held = removeInFlight(key);

            _currentProcessed.Add(key);

            rotateIfNecessary();

            return held;
        }
    }

    public IReadOnlyList<Envelope> Release(Envelope envelope)
    {
        var key = IdempotencyKey.For(envelope, _identity);

        lock (_locker)
        {
            var held = removeInFlight(key);

            // Deliberately also removes any processed record of this id. The failure path means the broker
            // is going to redeliver, and remembering the id would silently discard the retry.
            _currentProcessed.Remove(key);
            _previousProcessed.Remove(key);

            return held;
        }
    }

    private IReadOnlyList<Envelope> removeInFlight(IdempotencyKey key)
    {
        _currentInFlight.Remove(key, out var current);
        _previousInFlight.Remove(key, out var previous);

        if (current == null) return (IReadOnlyList<Envelope>?)previous ?? [];
        if (previous != null) current.AddRange(previous);
        return current;
    }

    private void rotateIfNecessary()
    {
        var now = _now();
        var byTime = now >= _nextRotation;
        var bySize = _currentProcessed.Count + _currentInFlight.Count >= _generationLimit;

        if (!byTime && !bySize)
        {
            return;
        }

        // GH-4199. Only a size-forced rotation is "early": the window did not elapse, so ids are being
        // forgotten sooner than configured. A rotation that is both is not early -- the clock got there too.
        if (bySize && !byTime)
        {
            EarlyRotations++;
            _earlyRotationCounter?.Add(1, _tags);
        }

        _previousProcessed = _currentProcessed;
        _currentProcessed = new HashSet<IdempotencyKey>();

        // GH-5533. An entry still holding duplicate deliveries survives the drop of the old previous generation:
        // those are unsettled broker messages, and forgetting the entry would leave them unsettled until the
        // channel closes or the lease runs out. Bounded by the broker's prefetch window, like the holds.
        var nextInFlight = new Dictionary<IdempotencyKey, List<Envelope>?>();
        foreach (var pair in _previousInFlight)
        {
            if (pair.Value is { Count: > 0 } && !_currentInFlight.ContainsKey(pair.Key))
            {
                nextInFlight[pair.Key] = pair.Value;
            }
        }

        _previousInFlight = _currentInFlight;
        _currentInFlight = nextInFlight;

        _nextRotation = now.Add(_rotation);
    }
}
