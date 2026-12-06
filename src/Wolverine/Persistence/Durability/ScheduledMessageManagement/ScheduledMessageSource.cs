namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

/// <summary>
/// GH-6222. Where Wolverine holds a scheduled message listed by <see cref="IMessageBus.QueryScheduledAsync" /> or
/// <see cref="Wolverine.Runtime.IWolverineRuntime.QueryScheduledAsync" />
/// </summary>
public enum ScheduledMessageSource
{
    /// <summary>
    /// A message store's inbox: the main store, an ancillary store, or a tenant's database. Durable
    /// </summary>
    Store,

    /// <summary>
    /// One of this process's in-memory schedulers, such as a buffered local queue's, or the one behind scheduled sends
    /// when there is no message store. Per process, and lost when the process stops
    /// </summary>
    InMemory,

    /// <summary>
    /// A durable outbox row bound for a broker that schedules natively, still waiting there unsent. Durable
    /// </summary>
    Outbox,

    /// <summary>
    /// A message handed to a broker to schedule natively. Wolverine knows only what this process remembers, plus the
    /// broker's handles when a transport keeps them in the message store, so these rows are not durable and the list
    /// need not be complete
    /// </summary>
    Native
}
