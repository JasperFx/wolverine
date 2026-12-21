namespace Wolverine.Persistence.Durability.EnvelopeManagement;

/// <summary>
/// What <see cref="OutgoingEnvelopeQuery" /> and <see cref="IncomingEnvelopeQuery" /> share: the filters both tables
/// have and the paging. A page is never larger than <see cref="MaxPageSize" />, and no row's body is ever read
/// </summary>
public abstract class StoredEnvelopeQuery
{
    /// <summary>
    /// The largest page a store returns. A larger <see cref="PageSize" /> is lowered to it
    /// </summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    /// The page to return, starting at 1. A value below 1 is read as 1
    /// </summary>
    public int PageNumber { get; set; } = 1;

    /// <summary>
    /// How many rows a page holds, from 1 to <see cref="MaxPageSize" />. A value outside that range is moved into it
    /// </summary>
    public int PageSize { get; set; } = 100;

    /// <summary>
    /// Only the rows owned by this node number. 0 is the rows no node owns, which any node may recover
    /// </summary>
    public int? OwnerId { get; set; }

    /// <summary>
    /// Only the rows with this stored message type name
    /// </summary>
    public string? MessageType { get; set; }

    /// <summary>
    /// When set, scopes the query to one tenant. For a multi-tenanted message store this routes the query to the
    /// tenant's database, and without it the query reads the main database. A message store that serves a single
    /// database ignores it, because the envelope tables keep no tenant column
    /// </summary>
    public string? TenantId { get; set; }

    internal int EffectivePageNumber => Math.Max(PageNumber, 1);

    internal int EffectivePageSize => Math.Clamp(PageSize, 1, MaxPageSize);

    internal int Offset => (EffectivePageNumber - 1) * EffectivePageSize;
}
