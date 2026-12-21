namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// One page of <see cref="IMessageStoreAdmin.QueryIncomingAsync" />
/// </summary>
public class IncomingEnvelopeResults
{
    /// <summary>
    /// How many rows match the query, across every page
    /// </summary>
    public int TotalCount { get; set; }

    public int PageNumber { get; set; }

    /// <summary>
    /// The page size the store used, after <see cref="StoredEnvelopeQuery.MaxPageSize" />
    /// </summary>
    public int PageSize { get; set; }

    /// <summary>
    /// Oldest <see cref="IncomingEnvelopeSummary.Timestamp" /> first, then by id
    /// </summary>
    public List<IncomingEnvelopeSummary> Envelopes { get; set; } = [];

    /// <summary>
    /// The message store the page was read from
    /// </summary>
    public Uri? DatabaseUri { get; set; }
}
