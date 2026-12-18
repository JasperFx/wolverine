namespace Wolverine.MQTT.Internals;

/// <summary>
///     #6756. How long the managed client waits before it reconnects after an established connection dropped. A
///     connection that stayed up for <see cref="StableConnection" /> reconnects at once, as it always did. One the broker
///     closed sooner, a broker that closes the connection on a refused SUBSCRIBE for instance, waits the auto reconnect
///     delay, doubled for every further short-lived connection in a row up to <see cref="MaximumDelay" />, so a broker that
///     keeps refusing is no longer reconnected to several times a second.
/// </summary>
internal class MqttReconnectBackoff
{
    public static readonly TimeSpan StableConnection = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private int _shortLivedConnections;

    public int ShortLivedConnections
    {
        get
        {
            lock (_lock)
            {
                return _shortLivedConnections;
            }
        }
    }

    public TimeSpan DelayAfterDrop(TimeSpan connectionLifetime, TimeSpan autoReconnectDelay)
    {
        lock (_lock)
        {
            if (connectionLifetime >= StableConnection)
            {
                _shortLivedConnections = 0;
                return TimeSpan.Zero;
            }

            _shortLivedConnections++;

            var ceiling = autoReconnectDelay > MaximumDelay ? autoReconnectDelay : MaximumDelay;
            var doublings = Math.Min(_shortLivedConnections - 1, 20);
            var delay = autoReconnectDelay * Math.Pow(2, doublings);

            return delay > ceiling ? ceiling : delay;
        }
    }
}
