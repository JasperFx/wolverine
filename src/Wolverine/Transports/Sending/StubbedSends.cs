using JasperFx.Core;
using System.Collections.Concurrent;
using ImTools;
using Wolverine.Tracking;

namespace Wolverine.Transports.Sending;

/// <summary>
///     GH-6564. What each stubbed external endpoint does with a send, by endpoint <see cref="Uri" />. Every
///     <see cref="NullSender" /> of a host shares one of these, so a switch made at runtime applies to the next send
/// </summary>
internal class StubbedSends
{
    /// <summary>
    ///     GH-6688. How many send attempts are kept. A long-lived test host sends a lot; the oldest attempts are dropped
    ///     first, and a specification only ever reads the ones its own act made
    /// </summary>
    internal const int MaximumRecordedAttempts = 10_000;

    private readonly object _lock = new();
    private ImHashMap<Uri, Behavior> _behaviors = ImHashMap<Uri, Behavior>.Empty;

    // GH-6688. Every send to a stubbed endpoint, in the order they were attempted
    private readonly ConcurrentQueue<StubbedSendAttempt> _attempts = new();
    private long _sequence;

    public void Fail(Uri destination, Exception? exception)
    {
        set(destination, new Failing(exception ?? new SimulatedSendFailureException(destination)));
    }

    public void Hang(Uri destination)
    {
        set(destination, new Hanging());
    }

    public void Restore(Uri destination)
    {
        lock (_lock)
        {
            if (_behaviors.TryFind(destination, out var existing)) existing.Release();
            _behaviors = _behaviors.Without(destination);
        }
    }

    public void RestoreAll()
    {
        lock (_lock)
        {
            foreach (var entry in _behaviors.Enumerate()) entry.Value.Release();
            _behaviors = ImHashMap<Uri, Behavior>.Empty;
        }
    }

    /// <summary>
    ///     Completes as the send to <paramref name="destination" /> should: at once, by throwing, or once the sends are
    ///     restored. GH-6688: every call is recorded as a <see cref="StubbedSendAttempt" />
    /// </summary>
    public ValueTask SendAsync(Uri destination, Envelope? envelope = null)
    {
        if (!_behaviors.TryFind(destination, out var behavior))
        {
            record(destination, envelope, StubbedSendOutcome.Accepted, null);
            return ValueTask.CompletedTask;
        }

        switch (behavior)
        {
            case Failing failing:
                record(destination, envelope, StubbedSendOutcome.Failed, failing.Exception);
                break;
            case Hanging:
                record(destination, envelope, StubbedSendOutcome.Hung, null);
                break;
        }

        return behavior.SendAsync();
    }

    /// <summary>
    ///     GH-6688. The sequence number of the latest attempt, or 0 before the first. An attempt made later has a higher one
    /// </summary>
    public long LastSequence => Interlocked.Read(ref _sequence);

    /// <summary>
    ///     GH-6688. The attempts still kept, oldest first
    /// </summary>
    public IReadOnlyList<StubbedSendAttempt> Attempts()
    {
        return _attempts.ToArray().OrderBy(x => x.Sequence).ToList();
    }

    /// <summary>
    ///     GH-6688. Forget every attempt made so far
    /// </summary>
    public void ClearAttempts()
    {
        _attempts.Clear();
    }

    private void record(Uri destination, Envelope? envelope, StubbedSendOutcome outcome, Exception? exception)
    {
        var sequence = Interlocked.Increment(ref _sequence);

        // GH-6821: the application's clock the route stamped on the envelope.
        // wall clock: only for an attempt without an envelope
        var at = envelope?.Clock?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        _attempts.Enqueue(new StubbedSendAttempt(sequence, destination, envelope?.Id ?? Guid.Empty,
            envelope?.MessageType, envelope?.Message?.GetType(), at, outcome, exception));

        while (_attempts.Count > MaximumRecordedAttempts && _attempts.TryDequeue(out _))
        {
        }
    }

    private void set(Uri destination, Behavior behavior)
    {
        lock (_lock)
        {
            if (_behaviors.TryFind(destination, out var existing)) existing.Release();
            _behaviors = _behaviors.AddOrUpdate(destination, behavior);
        }
    }

    private abstract class Behavior
    {
        public abstract ValueTask SendAsync();

        public virtual void Release()
        {
        }
    }

    private class Failing : Behavior
    {
        public Failing(Exception exception)
        {
            Exception = exception;
        }

        public Exception Exception { get; }

        public override ValueTask SendAsync()
        {
            return ValueTask.FromException(Exception);
        }
    }

    private class Hanging : Behavior
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask SendAsync()
        {
            return new ValueTask(_released.Task);
        }

        public override void Release()
        {
            _released.TrySetResult();
        }
    }
}
