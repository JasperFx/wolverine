using System.Data.Common;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Oracle;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace Wolverine.Oracle;

internal partial class OracleMessageStore
{
    public Task PollForScheduledMessagesAsync(IWolverineRuntime runtime, ILogger logger,
        DurabilitySettings durabilitySettings, CancellationToken cancellationToken)
    {
        // GH-6002: batch after batch while they come back full, each in its own short transaction
        return ScheduledMessageDrain.DrainAsync(runtime, durabilitySettings, _durability.RecoveryBatchSize, logger,
            token => pollOneScheduledBatchAsync(runtime, durabilitySettings, token), cancellationToken);
    }

    private async Task<ScheduledBatch> pollOneScheduledBatchAsync(IWolverineRuntime runtime,
        DurabilitySettings durabilitySettings, CancellationToken cancellationToken)
    {
        if (HasDisposed) return ScheduledBatch.None;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            var tx = (OracleTransaction)await conn.BeginTransactionAsync(cancellationToken);

            // Try to attain a row-level lock for scheduled jobs
            await using var lockCmd = conn.CreateCommand(
                $"SELECT lock_id FROM {SchemaName}.{Schema.LockTable.TableName} WHERE lock_id = :lockId FOR UPDATE NOWAIT");
            lockCmd.Transaction = tx;
            lockCmd.With("lockId", _settings.ScheduledJobLockId);

            bool gotLock;
            try
            {
                await lockCmd.ExecuteScalarAsync(cancellationToken);
                gotLock = true;
            }
            catch (OracleException ex) when (ex.Number == 54) // ORA-00054: resource busy
            {
                gotLock = false;
                await tx.RollbackAsync(cancellationToken);
            }

            if (gotLock)
            {
                var builder = ToOracleCommandBuilder();
                builder.Append(
                    $"SELECT {DatabaseConstants.IncomingFields} FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE status = '{EnvelopeStatus.Scheduled}' AND execution_time <= ");
                // GH-6181: due as the application's clock reads it, the clock every scheduled time was computed from
                var now = durabilitySettings.Clock.GetUtcNow();
                builder.AppendParameter(now);
                builder.Append($" ORDER BY execution_time FETCH FIRST {_durability.RecoveryBatchSize} ROWS ONLY");
                await using var cmd = builder.Compile();
                cmd.Connection = conn;
                cmd.Transaction = tx;

                var envelopes = await cmd.FetchListAsync(
                    reader => OracleEnvelopeReader.ReadIncomingAsync(reader, cancellationToken), cancellationToken);

                if (envelopes.Count == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return ScheduledBatch.None;
                }

                var fetched = envelopes.Count;

                // GH-6190: the read above takes no row locks, so a row cancelled (deleted) or rescheduled (moved
                // later) since then is not promoted here, and only the rows this promotion claimed may run
                await using var reassignCmd = conn.CreateCommand("");
                reassignCmd.Transaction = tx;
                reassignCmd.CommandText = writePromotionSql(reassignCmd, envelopes);
                reassignCmd.With("owner", durabilitySettings.AssignedNodeNumber);
                reassignCmd.With("now", now);
                await reassignCmd.ExecuteNonQueryAsync(_cancellation);

                // Read back, in the same transaction, the selected identities that are now Incoming and ours
                await using var claimedCmd = conn.CreateCommand("");
                claimedCmd.Transaction = tx;
                claimedCmd.CommandText = writeClaimedSql(claimedCmd, envelopes);
                claimedCmd.With("owner", durabilitySettings.AssignedNodeNumber);
                var claimed = new List<(Guid Id, string ReceivedAt)>();
                await using (var reader = await claimedCmd.ExecuteReaderAsync(_cancellation))
                {
                    while (await reader.ReadAsync(_cancellation))
                    {
                        claimed.Add((await OracleEnvelopeReader.ReadGuidAsync(reader, 0, _cancellation),
                            await reader.GetFieldValueAsync<string>(1, _cancellation)));
                    }
                }

                var promoted = DatabasePersistence.ClaimedByPromotion(envelopes, claimed);

                await tx.CommitAsync(cancellationToken);

                // Mirror onto the in-memory envelopes what the UPDATE above just did to their rows:
                // owning store (GH-2576) and promoted status (GH-4673).
                DatabasePersistence.MarkPromotedFromScheduled(promoted, this,
                    durabilitySettings.AssignedNodeNumber);

                await runtime.EnqueueDirectlyAsync(promoted);

                return new ScheduledBatch(fetched, promoted);
            }

            // Another node holds the scheduled job lock
            return ScheduledBatch.None;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// GH-4216. Builds the promotion statement for the batch the poller just selected. Two things it must
    /// not do, both of which the previous <c>WHERE id IN (...)</c> did:
    ///
    /// <list type="bullet">
    /// <item>Under <see cref="MessageIdentity.IdAndDestination"/> the identity is <c>(id, received_at)</c>, so
    /// matching on the id alone also rewrites a row for a different message that merely shares the id at
    /// another destination -- reassigning an <c>owner_id</c> the poller never selected. The pairs have to be
    /// matched together: an <c>id IN (...) AND received_at IN (...)</c> pair of lists would match the cross
    /// product, which is the same bug wearing a longer statement.</item>
    /// <item>Without a status predicate it also rewrites rows that are already Incoming or Handled, and
    /// promotes a scheduled sibling that is not due yet -- a message scheduled an hour out executes now. The
    /// load side already selects only Scheduled rows, so constraining the update to match costs nothing.</item>
    /// </list>
    ///
    /// Mirrors <c>PostgresqlMessageStore._reassignIncomingSql</c>, which does the same job through
    /// <c>unnest(@ids, @uris)</c>. See GH-4209 for the incident that first exposed the shape. Parameters are
    /// bound by name here -- Weasel's Oracle commands set <c>BindByName</c> -- so the order they are added in
    /// does not have to match the order they appear in the statement.
    /// </summary>
    private string writePromotionSql(DbCommand command, IReadOnlyList<Envelope> envelopes)
    {
        return $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET owner_id = :owner, status = '{EnvelopeStatus.Incoming}'{restartIncomingStaleClock} " +
               $"WHERE status = '{EnvelopeStatus.Scheduled}' AND {DatabaseConstants.ExecutionTime} <= :now AND ({writeIdentityClauses(command, envelopes)})";
    }

    /// <summary>
    ///     GH-6190. The rows the promotion claimed: the selected identities that are now Incoming and owned by this
    ///     node, read back in the promotion's transaction.
    /// </summary>
    private string writeClaimedSql(DbCommand command, IReadOnlyList<Envelope> envelopes)
    {
        return $"SELECT {DatabaseConstants.Id}, {DatabaseConstants.ReceivedAt} FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
               $"WHERE status = '{EnvelopeStatus.Incoming}' AND owner_id = :owner AND ({writeIdentityClauses(command, envelopes)})";
    }

    private string writeIdentityClauses(DbCommand command, IReadOnlyList<Envelope> envelopes)
    {
        var matchesById = _durability.MessageIdentity == MessageIdentity.IdOnly;
        var clauses = new List<string>(envelopes.Count);

        for (var i = 0; i < envelopes.Count; i++)
        {
            var idParameter = command.CreateParameter();
            idParameter.ParameterName = $"id_{i}";
            // Oracle stores the id as RAW(16), so it binds as bytes rather than as a Guid.
            idParameter.Value = envelopes[i].Id.ToByteArray();
            command.Parameters.Add(idParameter);

            if (matchesById)
            {
                clauses.Add($"id = :id_{i}");
                continue;
            }

            var uriParameter = command.CreateParameter();
            uriParameter.ParameterName = $"uri_{i}";
            uriParameter.Value = envelopes[i].Destination!.ToString();
            command.Parameters.Add(uriParameter);

            clauses.Add($"(id = :id_{i} AND {DatabaseConstants.ReceivedAt} = :uri_{i})");
        }

        return string.Join(" OR ", clauses);
    }
}
