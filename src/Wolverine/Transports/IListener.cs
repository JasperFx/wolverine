using Wolverine.Runtime;

namespace Wolverine.Transports;

public interface IListener : IChannelCallback, IAsyncDisposable
{
    Uri Address { get; }

    /// <summary>Whether an inline delivery needs a broker acknowledgement after its retry is persisted in the inbox.</summary>
    bool RequiresAckAfterPersistedRetry => false;

    /// <summary>
    ///     Stop the receiving of any new messages, but leave any connection
    ///     open for possible calls to Defer/Complete
    /// </summary>
    /// <returns></returns>
    ValueTask StopAsync();
}

public class CompoundListener : IListener
{
    public readonly List<IListener> Inner = new();

    // GH-6227. Guards Inner against TryReplace once the listener is stopping
    private readonly object _lock = new();
    private bool _stopped;

    public CompoundListener(Uri address)
    {
        Address = address;
    }

    /// <summary>
    ///     GH-6227. Swaps one of the inner listeners for a new one, so that one broker connection (a tenant's, under
    ///     broker-per-tenant) can be rebuilt without stopping the others. Returns false once this listener is stopping
    ///     or <paramref name="current" /> is no longer one of its listeners; the caller then still owns
    ///     <paramref name="replacement" /> and has to dispose it. On true, the caller still owns
    ///     <paramref name="current" />
    /// </summary>
    public bool TryReplace(IListener current, IListener replacement)
    {
        lock (_lock)
        {
            if (_stopped) return false;

            var index = Inner.IndexOf(current);
            if (index < 0) return false;

            Inner[index] = replacement;
            return true;
        }
    }

    private IListener[] stopAndTakeInner()
    {
        lock (_lock)
        {
            _stopped = true;
            return Inner.ToArray();
        }
    }

    public IHandlerPipeline? Pipeline => Inner.First().Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        throw new NotSupportedException();
    }

    public ValueTask DeferAsync(Envelope envelope)
    {
        throw new NotSupportedException();
    }

    public async ValueTask DisposeAsync()
    {
        var exceptions = new List<Exception>();
        foreach (var listener in stopAndTakeInner())
        {
            try
            {
                await listener.DisposeAsync();
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        }

        if (exceptions.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        if (exceptions.Count > 1) throw new AggregateException(exceptions);
    }

    public Uri Address { get; }
    public async ValueTask StopAsync()
    {
        var exceptions = new List<Exception>();
        foreach (var listener in stopAndTakeInner())
        {
            try
            {
                await listener.StopAsync();
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        }

        if (exceptions.Any()) throw new AggregateException(exceptions);
    }
}
