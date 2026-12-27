using JasperFx.Core;
using ImTools;

namespace Wolverine.Runtime.Partitioning;

/// <summary>
/// GH-6480. Slot transports, keyed by URI scheme (one per transport instance), on which a global-partitioned re-route
/// timed out, and until when later re-routes to ANY slot on them are deferred at once instead of each waiting out the
/// timeout again. Shared by every listener in one host, so one
/// timeout spares all of them. Read on every re-route, so the lookup is a lock-free <see cref="ImHashMap{K,V}"/>
/// read; writes happen only when a send times out or an abandoned one completes.
/// </summary>
internal class ReRouteCoolDowns
{
    private ImHashMap<string, DateTimeOffset> _until = ImHashMap<string, DateTimeOffset>.Empty;
    private readonly object _writeLock = new();

    public bool IsCoolingDown(string transport, DateTimeOffset now, out DateTimeOffset until)
    {
        return _until.TryFind(transport, out until) && until > now;
    }

    public void Start(string transport, DateTimeOffset until)
    {
        lock (_writeLock)
        {
            _until = _until.AddOrUpdate(transport, until);
        }
    }

    /// <summary>
    /// An abandoned send on this transport completed after all, so the transport is answering again
    /// </summary>
    public void End(string transport)
    {
        lock (_writeLock)
        {
            _until = _until.Without(transport);
        }
    }
}
