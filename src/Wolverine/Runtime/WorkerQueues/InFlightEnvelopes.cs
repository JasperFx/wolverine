namespace Wolverine.Runtime.WorkerQueues;

/// <summary>
/// GH-6805. Which recovered inbox envelopes this node is still working on.
/// </summary>
/// <remarks>
/// <para>A node that is declared dead but keeps running -- a long GC pause, a frozen VM -- has its node row ejected by
/// the leader, and the orphan sweep then hands its still-Incoming inbox rows back to any node (<c>owner_id = 0</c>).
/// Some of those messages are still queued or running in this node's own receivers. When inbox recovery on this same
/// node claims those rows, it must not queue the messages a second time: the copy already in memory finishes and marks
/// the row handled as it always would.</para>
///
/// <para>The rows are still claimed, so they are owned by this node again exactly as they were before the sweep, and
/// no other node's recovery can take them. Only the enqueue is skipped.</para>
///
/// <para>The lookup reads what <see cref="DurableReceiver" /> already keeps for GH-6431, for batch members, and for
/// partitioned-slot expansion copies (GH-6867), so the receive path pays nothing for it. It runs once per recovered
/// page, on the recovery path only.</para>
/// </remarks>
internal static class InFlightEnvelopes
{
    /// <summary>
    /// The ids among <paramref name="candidates" /> that a durable receiver of <paramref name="runtime" /> answering to
    /// <paramref name="destination" /> is still working on. Null when there are none.
    /// </summary>
    public static HashSet<Guid>? Find(object? runtime, Uri destination, IReadOnlyList<Envelope> candidates)
    {
        if (runtime == null || candidates.Count == 0) return null;

        HashSet<Guid>? ids = null;
        HashSet<Guid>? inFlight = null;

        foreach (var receiver in DurableReceiverRegistry.ReceiversOf(runtime))
        {
            if (!receiver.AnswersTo(destination)) continue;

            if (ids == null)
            {
                ids = new HashSet<Guid>(candidates.Count);
                foreach (var candidate in candidates) ids.Add(candidate.Id);
            }

            inFlight ??= new HashSet<Guid>();
            receiver.CollectInFlight(ids, inFlight);
        }

        return inFlight is { Count: > 0 } ? inFlight : null;
    }

    /// <summary>
    /// <paramref name="envelopes" /> without the ones in <paramref name="inFlight" />
    /// </summary>
    public static IReadOnlyList<Envelope> Without(IReadOnlyList<Envelope> envelopes, HashSet<Guid>? inFlight,
        out int skipped)
    {
        skipped = 0;
        if (inFlight == null || envelopes.Count == 0) return envelopes;

        var rest = new List<Envelope>(envelopes.Count);
        foreach (var envelope in envelopes)
        {
            if (inFlight.Contains(envelope.Id))
            {
                skipped++;
            }
            else
            {
                rest.Add(envelope);
            }
        }

        return skipped == 0 ? envelopes : rest;
    }
}
