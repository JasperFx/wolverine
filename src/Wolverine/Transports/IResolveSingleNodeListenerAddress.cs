namespace Wolverine.Transports;

/// <summary>
///     GH-7163. A transport whose single node listeners stamp inbox rows with an address that no endpoint is registered
///     under on every node, and that <see cref="ITransport.TryResolveListenerAddress" /> deliberately leaves alone. The
///     PostgreSQL queues are the case: an exclusive queue with a database per tenant listens through one sticky agent per
///     database, whose endpoint exists only on the node running that agent. The durability agent asks this so that it
///     leaves those rows to that listener on any node, rather than recovering them into a local queue
/// </summary>
internal interface IResolveSingleNodeListenerAddress
{
    /// <summary>
    ///     The address of the single node listener endpoint the rows received at <paramref name="receivedAt" /> belong
    ///     to, or null when that address is not one of those
    /// </summary>
    Uri? TryResolveSingleNodeListenerAddress(Uri receivedAt);
}
