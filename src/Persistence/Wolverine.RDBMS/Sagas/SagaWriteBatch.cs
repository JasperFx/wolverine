using System.Data.Common;

namespace Wolverine.RDBMS.Sagas;

/// <summary>
///     GH-7115. A statement of a saga's transaction that is built when it is asked for and sent with the others when the
///     storage commits. <see cref="AfterExecuted" /> gets the statement's own row count, so a version check can refuse a
///     stale write before anything is committed
/// </summary>
internal readonly record struct BatchedWrite(DbCommand Command, Func<int, CancellationToken, Task>? AfterExecuted);

/// <summary>
///     GH-7115. A lightweight saga schema that can build its writes without sending them, so the saga storage sends the
///     state and the inbox "handled" mark in one batch
/// </summary>
internal interface IBatchedSagaSchema<in TSaga> where TSaga : Saga
{
    ValueTask<BatchedWrite> BuildInsertAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken);
    ValueTask<BatchedWrite> BuildUpdateAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken);
    ValueTask<BatchedWrite> BuildDeleteAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
///     GH-7115. A message database that can build the statements marking an incoming envelope handled in somebody else's
///     transaction, without sending them
/// </summary>
internal interface IBatchesInboxMarks
{
    IReadOnlyList<BatchedWrite> BuildMarkAsHandledInTransaction(DbConnection conn, DbTransaction tx, Envelope envelope,
        DateTimeOffset keepUntil);

    /// <summary>
    ///     Whether the provider's batches report each command's own row count, which the version check and the
    ///     handled-elsewhere fence read. MySqlConnector's did not (GH-7115), so MySQL sends one statement at a time
    /// </summary>
    bool BatchesCommands { get; }
}

internal static class SagaWriteBatch
{
    /// <summary>
    ///     Sends <paramref name="writes" /> in <paramref name="tx" />: in one round trip when the provider can batch
    ///     commands, one at a time otherwise. Every statement's check runs after the batch, in order, and before the caller
    ///     commits, so a failed check leaves the transaction to roll back
    /// </summary>
    public static async Task ExecuteAsync(DbConnection conn, DbTransaction tx, IReadOnlyList<BatchedWrite> writes,
        bool batches, CancellationToken token)
    {
        if (writes.Count == 0) return;

        if (writes.Count == 1 || !batches || !conn.CanCreateBatch)
        {
            await ExecuteOneAtATimeAsync(tx, writes, token).ConfigureAwait(false);
            return;
        }

        await using var batch = conn.CreateBatch();
        batch.Transaction = tx;

        foreach (var write in writes)
        {
            var command = batch.CreateBatchCommand();
            command.CommandText = write.Command.CommandText;
            command.CommandType = write.Command.CommandType;

            // A parameter belongs to one collection at a time
            var parameters = write.Command.Parameters.Cast<DbParameter>().ToArray();
            write.Command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.Add(parameter);

            batch.BatchCommands.Add(command);
            await write.Command.DisposeAsync().ConfigureAwait(false);
        }

        await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);

        for (var i = 0; i < writes.Count; i++)
        {
            if (writes[i].AfterExecuted is { } check)
            {
                await check(batch.BatchCommands[i].RecordsAffected, token).ConfigureAwait(false);
            }
        }
    }

    public static async Task ExecuteOneAtATimeAsync(DbTransaction tx, IReadOnlyList<BatchedWrite> writes,
        CancellationToken token)
    {
        foreach (var write in writes)
        {
            await using var command = write.Command;
            command.Transaction = tx;
            var count = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            if (write.AfterExecuted is { } check) await check(count, token).ConfigureAwait(false);
        }
    }
}
