using ImTools;
using Wolverine.Tracking;

namespace Wolverine.Transports.Sending;

/// <summary>
///     GH-6564. What each stubbed external endpoint does with a send, by endpoint <see cref="Uri" />. Every
///     <see cref="NullSender" /> of a host shares one of these, so a switch made at runtime applies to the next send
/// </summary>
internal class StubbedSends
{
    private readonly object _lock = new();
    private ImHashMap<Uri, Behavior> _behaviors = ImHashMap<Uri, Behavior>.Empty;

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
            _behaviors = _behaviors.Remove(destination);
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
    ///     restored
    /// </summary>
    public ValueTask SendAsync(Uri destination)
    {
        return _behaviors.TryFind(destination, out var behavior) ? behavior.SendAsync() : ValueTask.CompletedTask;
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
        private readonly Exception _exception;

        public Failing(Exception exception)
        {
            _exception = exception;
        }

        public override ValueTask SendAsync()
        {
            return ValueTask.FromException(_exception);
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
