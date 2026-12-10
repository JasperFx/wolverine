using System.Data.Common;
using Weasel.Core;
using Wolverine.Persistence.Durability;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T>
{
    /// <summary>
    ///     GH-5671. The stored messages counted by message type name: incoming and scheduled envelopes, dead letters that
    ///     are not archived, and actor reminders when this store keeps them. Grouped in the database, so only distinct type
    ///     names travel back. Plain SQL that every relational provider built on this class accepts
    /// </summary>
    public virtual async Task<IReadOnlyList<StoredMessageTypeCount>?> FetchStoredMessageTypesAsync(
        CancellationToken token)
    {
        var counts = new List<StoredMessageTypeCount>();

        await using var conn = await DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        try
        {
            var incoming = conn.CreateCommand(
                $"select {DatabaseConstants.MessageType}, {DatabaseConstants.Status}, count(*) from {QuotedTableNameFor(DatabaseConstants.IncomingTable)} " +
                $"where {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}' " +
                $"group by {DatabaseConstants.MessageType}, {DatabaseConstants.Status}");

            await readStoredMessageTypesAsync(incoming, counts, status => status == EnvelopeStatus.Scheduled.ToString()
                ? StoredMessageLocation.Scheduled
                : StoredMessageLocation.Incoming, token).ConfigureAwait(false);

            var deadLetters = conn.CreateCommand(
                $"select {DatabaseConstants.MessageType}, null, count(*) from {QuotedTableNameFor(DatabaseConstants.DeadLetterTable)} " +
                $"where {DatabaseConstants.ArchivedAt} is null group by {DatabaseConstants.MessageType}");

            await readStoredMessageTypesAsync(deadLetters, counts, _ => StoredMessageLocation.DeadLetter, token)
                .ConfigureAwait(false);

            if (Actors.Enabled)
            {
                var reminders = conn.CreateCommand(
                    $"select {DatabaseConstants.ReminderMessageType}, null, count(*) from {ActorRemindersFullName} " +
                    $"group by {DatabaseConstants.ReminderMessageType}");

                await readStoredMessageTypesAsync(reminders, counts, _ => StoredMessageLocation.ActorReminder, token)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }

        return counts;
    }

    private static async Task readStoredMessageTypesAsync(DbCommand command, List<StoredMessageTypeCount> counts,
        Func<string?, StoredMessageLocation> location, CancellationToken token)
    {
        await using (command)
        {
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (await reader.IsDBNullAsync(0, token).ConfigureAwait(false)) continue;

                var messageType = reader.GetString(0);
                var status = await reader.IsDBNullAsync(1, token).ConfigureAwait(false) ? null : reader.GetValue(1).ToString();
                var count = Convert.ToInt64(reader.GetValue(2));

                counts.Add(new StoredMessageTypeCount(messageType, location(status), count));
            }
        }
    }
}
