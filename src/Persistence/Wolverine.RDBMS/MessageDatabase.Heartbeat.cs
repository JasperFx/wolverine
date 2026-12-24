using Wolverine.Persistence.Durability;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T> : IMessageInboxHeartbeat
{
    // Well under SQL Server's 2,100-parameter ceiling, the tightest of the supported databases
    private const int HeartbeatChunkSize = 500;

    /// <summary>
    /// Restart the <see cref="DurabilitySettings.InboxStaleTime" /> clock of rows this node is still holding in
    /// memory, on the same clock as the column's default. Only rows still waiting to run and still owned by
    /// <paramref name="ownerId" /> are touched. A no-op unless InboxStaleTime is set, since the column only
    /// exists then.
    /// </summary>
    public async Task RestartStaleClockAsync(int ownerId, IReadOnlyList<Envelope> envelopes)
    {
        if (!Durability.InboxStaleTime.HasValue || envelopes.Count == 0) return;

        // One command per receiving address and chunk, so no command carries more than one chunk's ids. Appended
        // to a single command, the chunks' parameters added up: from 2,089 held envelopes SQL Server refused the
        // whole heartbeat, on every tick. A chunk that fails leaves the earlier ones restarted, and the receiver
        // sends them all again on its next tick
        foreach (var byAddress in envelopes.GroupBy(x => x.Destination!.ToString()))
        {
            foreach (var chunk in byAddress.Chunk(HeartbeatChunkSize))
            {
                var builder = ToCommandBuilder();
                builder.Append(
                    $"update {QuotedTableNameFor(DatabaseConstants.IncomingTable)} set {DatabaseConstants.Timestamp} = {currentTimestampSql} where {DatabaseConstants.OwnerId} = ");
                builder.AppendParameter(ownerId);
                builder.Append($" and {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' and {DatabaseConstants.ReceivedAt} = ");
                builder.AppendParameter(byAddress.Key);
                builder.Append($" and {DatabaseConstants.Id} in (");
                for (var i = 0; i < chunk.Length; i++)
                {
                    if (i > 0) builder.Append(", ");
                    builder.AppendParameter(chunk[i].Id);
                }

                builder.Append(");");

                await executeCommandBatch(builder, _cancellation).ConfigureAwait(false);
            }
        }
    }
}
