using Wolverine.Configuration;
using Wolverine.ErrorHandling;

namespace Wolverine.SqlServer.Transport;

public class SqlServerListenerConfiguration : ListenerConfiguration<SqlServerListenerConfiguration, SqlServerQueue>
{
    public SqlServerListenerConfiguration(SqlServerQueue endpoint) : base(endpoint)
    {
    }

    public SqlServerListenerConfiguration(Func<SqlServerQueue> source) : base(source)
    {
    }

    /// <summary>
    ///     The maximum number of messages to receive in a single batch when listening
    ///     in either buffered or durable modes. The default is 20.
    /// </summary>
    public SqlServerListenerConfiguration MaximumMessagesToReceive(int maximum)
    {
        add(e => e.MaximumMessagesToReceive = maximum);
        return this;
    }

    /// <summary>
    ///     Configure how often to poll for new messages when the queue is idle.
    ///     If not set, falls back to DurabilitySettings.ScheduledJobPollingTime (default 5s).
    ///     The queue of an actor slot is read every 250 milliseconds instead, unless you set this.
    /// </summary>
    public SqlServerListenerConfiguration PollingInterval(TimeSpan interval)
    {
        add(e => e.PollingInterval = interval);
        return this;
    }

    /// <summary>
    ///     Configure how often the scheduled message loop moves due scheduled messages into this queue
    ///     and deletes expired rows, separately from <see cref="PollingInterval"/>. If not set, falls back
    ///     to the polling interval, and then to DurabilitySettings.ScheduledJobPollingTime (default 5s).
    /// </summary>
    public SqlServerListenerConfiguration ScheduledMessagePollingInterval(TimeSpan interval)
    {
        add(e => e.ScheduledMessagePollingInterval = interval);
        return this;
    }

    /// <summary>
    ///     Add circuit breaker exception handling to this listener
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public SqlServerListenerConfiguration CircuitBreaker(Action<CircuitBreakerOptions>? configure = null)
    {
        add(e =>
        {
            e.CircuitBreakerOptions = new CircuitBreakerOptions();
            configure?.Invoke(e.CircuitBreakerOptions);
        });

        return this;
    }
}