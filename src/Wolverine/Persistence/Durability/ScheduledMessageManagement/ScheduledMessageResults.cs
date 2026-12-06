namespace Wolverine.Persistence.Durability.ScheduledMessageManagement;

public class ScheduledMessageResults
{
    public int TotalCount { get; set; }
    public List<ScheduledMessageSummary> Messages { get; set; } = [];
    public int PageNumber { get; set; }
    public Uri? DatabaseUri { get; set; }

    /// <summary>
    /// GH-6222. How many scheduled messages match the query in each place Wolverine holds them, across every page.
    /// Filled in by <see cref="IMessageBus.QueryScheduledAsync" /> and
    /// <see cref="Wolverine.Runtime.IWolverineRuntime.QueryScheduledAsync" />, and empty from a message store's own query
    /// </summary>
    public Dictionary<ScheduledMessageSource, int> CountsBySource { get; set; } = new();
}
