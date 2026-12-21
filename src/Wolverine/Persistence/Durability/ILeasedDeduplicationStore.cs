namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-6809. An opt-in companion to <see cref="IDeduplicationStore" /> for a claim that is held on a short
/// <b>lease</b> while the work runs, and extended to the full deduplication window once the work succeeds.
///
/// <para>
/// A gRPC <c>[Deduplicated]</c> method commits its claim before the call is forwarded, and only the compensating
/// release gives it back when the call fails. A process killed mid-call never runs that release, so a claim made for
/// the whole window refuses every retry with that key until the window ends, though the work was never done. A claim
/// made for a lease strands the key only until the lease runs out: a later claim for the same id finds the lease
/// expired and takes the claim over.
/// </para>
///
/// <para>
/// A separate interface rather than new members on <see cref="IDeduplicationStore" />, because that is a documented
/// extension point and a third-party implementation must keep compiling and loading unchanged. Wolverine uses this
/// when the store offers it and falls back to <see cref="IDeduplicationStore.TryClaimAsync" /> for the whole window
/// when it does not, which is the behaviour from before leases existed.
/// </para>
/// </summary>
public interface ILeasedDeduplicationStore
{
    /// <summary>
    /// Claim <paramref name="deduplicationId" /> until <paramref name="leaseExpires" />. Returns <see langword="true" />
    /// when the caller now holds the claim: either nobody held it, or the claim that held it had expired by
    /// <paramref name="utcNow" /> (a lease that ran out, or a window that ended before the reaper removed it), and
    /// this call took it over. Returns <see langword="false" /> when an unexpired claim holds the id.
    /// </summary>
    /// <remarks>
    /// The same atomicity rules as <see cref="IDeduplicationStore.TryClaimAsync" />: a new claim is an INSERT
    /// arbitrated by the database's unique constraint, never a SELECT followed by an INSERT, and taking an expired
    /// claim over is ONE conditional UPDATE keyed on the id and on the old expiry having passed. Two callers racing to
    /// take over the same expired claim cannot both come away holding it.
    /// </remarks>
    /// <param name="deduplicationId">The application-defined logical id. Never null or empty.</param>
    /// <param name="leaseExpires">When the lease runs out unless it is extended. Callers pass a UTC value.</param>
    /// <param name="utcNow">
    /// The application's current time (<see cref="DurabilitySettings" />' clock), against which an existing claim is
    /// judged expired. Passed in rather than read by the store, so the store and the caller agree on what "now" is.
    /// </param>
    Task<bool> TryClaimWithLeaseAsync(string deduplicationId, DateTimeOffset leaseExpires, DateTimeOffset utcNow,
        CancellationToken cancellation = default);

    /// <summary>
    /// Move the expiry of the claim on <paramref name="deduplicationId" /> to <paramref name="expires" />, which is how
    /// a leased claim becomes a claim for the whole deduplication window once the work has succeeded. Returns
    /// <see langword="false" /> when there is no claim on the id to extend.
    /// </summary>
    /// <remarks>
    /// Keyed on the id alone. A call that outlived its lease and had its claim taken over extends the claim of the
    /// call that took it over; both did the work, so the id is held either way. That is the cost of a lease shorter
    /// than the call, and why the lease should sit comfortably above the time a call takes.
    /// </remarks>
    Task<bool> ExtendClaimAsync(string deduplicationId, DateTimeOffset expires, CancellationToken cancellation = default);
}
