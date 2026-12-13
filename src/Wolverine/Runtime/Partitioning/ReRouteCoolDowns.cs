using ImTools;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
/// GH-6480. Slot endpoints whose last global-partitioned re-route timed out, and until when later re-routes to them
/// are deferred at once instead of each waiting out the timeout again. Shared by every listener in one host, so one
/// timeout spares all of them. Read on every re-route, so the lookup is a lock-free <see cref="ImHashMap{K,V}"/>
/// read; writes happen only when a send times out or an abandoned one completes.
/// </summary>
internal class ReRouteCoolDowns
{
    private ImHashMap<Uri, DateTimeOffset> _until = ImHashMap<Uri, DateTimeOffset>.Empty;
    private readonly object _writeLock = new();

    public bool IsCoolingDown(Uri destination, DateTimeOffset now, out DateTimeOffset until)
    {
        return _until.TryFind(destination, out until) && until > now;
    }

    public void Start(Uri destination, DateTimeOffset until)
    {
        lock (_writeLock)
        {
            _until = _until.AddOrUpdate(destination, until);
        }
    }

    /// <summary>
    /// The abandoned send to this destination completed after all, so the transport is answering again
    /// </summary>
    public void End(Uri destination)
    {
        lock (_writeLock)
        {
            _until = _until.Remove(destination);
        }
    }
}
