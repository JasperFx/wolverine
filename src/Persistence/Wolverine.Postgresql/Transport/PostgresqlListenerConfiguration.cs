using Wolverine.Configuration;
using Wolverine.ErrorHandling;

namespace Wolverine.Postgresql.Transport;

public class PostgresqlListenerConfiguration : ListenerConfiguration<PostgresqlListenerConfiguration, PostgresqlQueue>
{
    public PostgresqlListenerConfiguration(PostgresqlQueue endpoint) : base(endpoint)
    {
    }

    public PostgresqlListenerConfiguration(Func<PostgresqlQueue> source) : base(source)
    {
    }

    /// <summary>
    ///     The maximum number of messages to receive in a single batch when listening
    ///     in either buffered or durable modes. The default is 20.
    /// </summary>
    public PostgresqlListenerConfiguration MaximumMessagesToReceive(int maximum)
    {
        add(e => e.MaximumMessagesToReceive = maximum);
        return this;
    }

    /// <summary>
    ///     Configure how often to poll for new messages when the queue is idle.
    ///     If not set, falls back to DurabilitySettings.ScheduledJobPollingTime (default 5s).
    ///     The queue of an actor slot is read every 250 milliseconds instead, unless you set this or queue
    ///     notifications are on.
    /// </summary>
    public PostgresqlListenerConfiguration PollingInterval(TimeSpan interval)
    {
        add(e => e.PollingInterval = interval);
        return this;
    }

    /// <summary>
    ///     Configure how often the scheduled message loop moves due scheduled messages into this queue
    ///     and deletes expired rows, separately from <see cref="PollingInterval"/>. If not set, falls back
    ///     to the polling interval, and then to DurabilitySettings.ScheduledJobPollingTime (default 5s).
    /// </summary>
    public PostgresqlListenerConfiguration ScheduledMessagePollingInterval(TimeSpan interval)
    {
        add(e => e.ScheduledMessagePollingInterval = interval);
        return this;
    }

    /// <summary>
    ///     Add circuit breaker exception handling to this listener
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public PostgresqlListenerConfiguration CircuitBreaker(Action<CircuitBreakerOptions>? configure = null)
    {
        add(e =>
        {
            e.CircuitBreakerOptions = new CircuitBreakerOptions();
            configure?.Invoke(e.CircuitBreakerOptions);
        });

        return this;
    }
}