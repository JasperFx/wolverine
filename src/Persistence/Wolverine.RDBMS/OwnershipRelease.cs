using System.Data;

namespace Wolverine.RDBMS;

/// <summary>
///     GH-6142. Hands every envelope row matching <see cref="Predicate" /> back to any node (<c>owner_id = 0</c>).
///     See <see cref="IReleaseOwnershipByKey" /> for how a provider that opts in carries it out.
/// </summary>
/// <param name="Table">The table name, already qualified and quoted for the provider</param>
/// <param name="IsIncoming">
///     True for the inbox, whose row identity includes <c>received_at</c> under
///     <see cref="MessageIdentity.IdAndDestination" />
/// </param>
/// <param name="Predicate">
///     The rows to release, with named parameters. It is applied twice: once to find the rows and again in the
///     update of each one, so a row that stopped matching in between is left alone
/// </param>
internal sealed record OwnershipRelease(string Table, bool IsIncoming, string Predicate)
{
    public List<(string Name, object Value, DbType? DbType)> Parameters { get; } = [];

    /// <summary>
    ///     The most rows one release hands back. The rest wait for the next run
    /// </summary>
    public int? MaxRows { get; init; }

    public OwnershipRelease With(string name, object value, DbType? dbType = null)
    {
        Parameters.Add((name, value, dbType));
        return this;
    }
}

/// <summary>
///     GH-6142. Implemented by every <see cref="MessageDatabase{T}" />; <see cref="ReleasesOwnershipByKey" /> is
///     true for the providers whose owner releases have to find their rows first and update them by primary key
///     (MySQL and SQL Server).
/// </summary>
/// <remarks>
///     <para>
///         Marking an envelope as handled updates its row by primary key, so it locks the row first and then the
///         row's secondary index entries (<c>status</c>/<c>keep_until</c> and <c>owner_id</c>), which it changes.
///         An <c>update ... set owner_id = 0 where owner_id = @owner</c>, or the stale-inbox sweep's
///         <c>where status = 'Incoming' and timestamp &lt;= @stale</c>, reaches its rows through one of those
///         indexes instead, and so locks the index entry first and then the row. On InnoDB and SQL Server both are
///         locks, and the two statements deadlock whenever they meet on the same row.
///     </para>
///     <para>
///         A release by key reads the matching keys without locking anything, then updates each row by its primary
///         key, in key order (as <see cref="MessageDatabase{T}.TryClaimIncomingAsync" /> does), so it takes its locks
///         in the same order as the mark does. PostgreSQL locks rows rather than index entries, and SQLite has a
///         single writer, so neither has the cycle and both keep their single statement.
///     </para>
/// </remarks>
internal interface IReleaseOwnershipByKey
{
    bool ReleasesOwnershipByKey { get; }

    /// <summary>
    ///     Release the matching rows. Returns how many rows were released
    /// </summary>
    Task<int> ReleaseOwnershipByKeyAsync(OwnershipRelease release, CancellationToken token);
}
