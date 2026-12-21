namespace Wolverine.RDBMS.Transport;

/// <summary>
/// GH-6777. What one pop of a database queue returned. A listener paces its next poll on <see cref="RowCount" />,
/// not on the envelopes it kept: a full batch with a discarded duplicate in it still means more is waiting, and
/// a batch that was nothing but duplicates is not an idle queue.
/// </summary>
/// <param name="Envelopes">The envelopes to process</param>
/// <param name="RowCount">The rows that left the queue, which also counts the duplicates that were discarded</param>
internal record PoppedBatch(IReadOnlyList<Envelope> Envelopes, int RowCount)
{
    public static readonly PoppedBatch Empty = new([], 0);

    /// <summary>
    /// A pop that discards nothing, so every row it took is an envelope
    /// </summary>
    public static PoppedBatch Of(IReadOnlyList<Envelope> envelopes) => new(envelopes, envelopes.Count);
}
