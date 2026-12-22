using System.Text;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Oracle;
using Wolverine.Oracle.Schema;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Oracle;

/// <summary>
///     GH-5016. Oracle's part in an externally triggered durability pass under
///     <see cref="DurabilityMode.ServerlessWithOutbox" />
/// </summary>
internal partial class OracleMessageStore : IMessageStoreWithDurabilityPass, IStaleOutgoingSource,
    IDurabilityPassInboxSource
{
    /// <summary>
    ///     The row in this schema's lock table whose <c>FOR UPDATE NOWAIT</c> lock keeps two overlapping durability
    ///     passes against the same message schema from sending the same rows twice. The same row-lock mechanism
    ///     as <see cref="OracleAdvisoryLock" />, because Oracle has no advisory locks without DBMS_LOCK grants
    /// </summary>
    internal int DurabilityPassLockId => $"{SchemaName}:durability-pass".GetDeterministicHashCode();

    public async Task<IAsyncDisposable?> TryAcquireDurabilityPassLockAsync(CancellationToken token)
    {
        // A dedicated connection for as long as the pass runs. The row lock belongs to the open transaction
        // on it, so it cannot go back to the pool until the pass is done
        var conn = await _dataSource.OpenConnectionAsync(token);
        OracleTransaction? tx = null;

        try
        {
            await using (var ensureCmd = conn.CreateCommand(
                             $"MERGE INTO {SchemaName}.{LockTable.TableName} t " +
                             "USING DUAL ON (t.lock_id = :lockId) " +
                             "WHEN NOT MATCHED THEN INSERT (lock_id) VALUES (:lockId)"))
            {
                ensureCmd.With("lockId", DurabilityPassLockId);

                try
                {
                    await ensureCmd.ExecuteNonQueryAsync(token);
                }
                catch (OracleException e) when (e.Number == 1)
                {
                    // Another pass inserted the row first, which is all this needed
                }
            }

            tx = (OracleTransaction)await conn.BeginTransactionAsync(token);

            await using var lockCmd = conn.CreateCommand(
                $"SELECT lock_id FROM {SchemaName}.{LockTable.TableName} WHERE lock_id = :lockId FOR UPDATE NOWAIT");
            lockCmd.Transaction = tx;
            lockCmd.With("lockId", DurabilityPassLockId);

            try
            {
                await lockCmd.ExecuteScalarAsync(token);
                return new DurabilityPassLock(conn, tx);
            }
            catch (OracleException e) when (e.Number == 54) // ORA-00054: resource busy
            {
                await tx.RollbackAsync(token);
                await tx.DisposeAsync();
                await conn.DisposeAsync();
                return null;
            }
        }
        catch
        {
            if (tx != null) await tx.DisposeAsync();
            await conn.DisposeAsync();
            throw;
        }
    }

    public IReadOnlyList<IDurabilityPassStep> BuildDurabilityPassSteps(IWolverineRuntime runtime)
    {
        return
        [
            new RecoverStaleOutgoingStep(this, this, runtime.LoggerFactory.CreateLogger<RecoverStaleOutgoingStep>()),
            new ReleaseScheduledMessagesStep(this, this, runtime.LoggerFactory.CreateLogger<ReleaseScheduledMessagesStep>()),
            new RecoverIncomingMessagesStep(this, this, runtime.LoggerFactory.CreateLogger<RecoverIncomingMessagesStep>()),
            new DeleteExpiredRowsStep(this, runtime.LoggerFactory.CreateLogger<DeleteExpiredRowsStep>())
        ];
    }

    public async Task<IReadOnlyList<Envelope>> LoadStaleOutgoingAsync(DateTimeOffset? staleBefore, Guid[] excluded,
        int limit, CancellationToken token)
    {
        if (HasDisposed) return [];

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var sql = new StringBuilder(
            $"SELECT {DatabaseConstants.OutgoingFields} FROM {SchemaName}.{DatabaseConstants.OutgoingTable}");
        writeStaleOutgoingPredicate(cmd, sql, staleBefore, excluded);

        // Oldest first wherever the stale clock exists
        if (_durability.OutboxStaleTime.HasValue)
        {
            sql.Append($" ORDER BY {DatabaseConstants.Timestamp}");
        }

        sql.Append($" FETCH FIRST {limit} ROWS ONLY");
        cmd.CommandText = sql.ToString();

        return await cmd.FetchListAsync(r => OracleEnvelopeReader.ReadOutgoingAsync(r, token), token);
    }

    public async Task<int> CountStaleOutgoingAsync(DateTimeOffset? staleBefore, Guid[] excluded,
        CancellationToken token)
    {
        if (HasDisposed) return 0;

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var sql = new StringBuilder($"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.OutgoingTable}");
        writeStaleOutgoingPredicate(cmd, sql, staleBefore, excluded);
        cmd.CommandText = sql.ToString();

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
    }

    public async Task RestartStaleOutgoingAsync(IReadOnlyList<Envelope> envelopes, CancellationToken token)
    {
        // Only when OutboxStaleTime is set: the timestamp column is always there since 7.0 (GH-5193), unless
        // AlwaysProvisionOptionalSchemaObjects is off, in which case only with OutboxStaleTime
        if (HasDisposed || envelopes.Count == 0 || !_durability.OutboxStaleTime.HasValue) return;

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        // The same expression as the column's default. At most MaxExcludedIds ids per call, below Oracle's 1,000
        // expression ceiling for an IN list
        cmd.CommandText =
            $"UPDATE {SchemaName}.{DatabaseConstants.OutgoingTable} SET {DatabaseConstants.Timestamp} = SYSTIMESTAMP AT TIME ZONE 'UTC' " +
            $"WHERE {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode} AND {DatabaseConstants.Id} IN ({cmd.WithIdList("restarted", envelopes.Select(x => x.Id).ToArray())})";

        await cmd.ExecuteNonQueryAsync(token);
    }

    // owner_id = 0 [and timestamp <= :stale] [and id not in (:excluded)]
    private void writeStaleOutgoingPredicate(OracleCommand cmd, StringBuilder sql, DateTimeOffset? staleBefore,
        Guid[] excluded)
    {
        sql.Append($" WHERE {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode}");

        // Only when OutboxStaleTime is set: the timestamp column is always there since 7.0 (GH-5193), unless
        // AlwaysProvisionOptionalSchemaObjects is off, in which case only with OutboxStaleTime
        if (staleBefore.HasValue && _durability.OutboxStaleTime.HasValue)
        {
            // GH-6823: on the database's clock, which writes the timestamp column. staleBefore only says to apply the
            // stale time
            sql.Append($" AND {DatabaseConstants.Timestamp} <= {CutoffSql(_durability.OutboxStaleTime.Value)}");
        }

        writeExcluded(cmd, sql, excluded);
    }

    public async Task<IReadOnlyList<Envelope>> LoadDueScheduledAsync(DateTimeOffset now, Guid[] excluded, int limit,
        CancellationToken token)
    {
        if (HasDisposed) return [];

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var sql = new StringBuilder(
            $"SELECT {DatabaseConstants.IncomingFields} FROM {SchemaName}.{DatabaseConstants.IncomingTable}");
        writeDueScheduledPredicate(cmd, sql, now, excluded);
        sql.Append($" ORDER BY {DatabaseConstants.ExecutionTime} FETCH FIRST {limit} ROWS ONLY");
        cmd.CommandText = sql.ToString();

        return await loadIncomingAsync(cmd, token);
    }

    public async Task<int> CountDueScheduledAsync(DateTimeOffset now, Guid[] excluded, CancellationToken token)
    {
        if (HasDisposed) return 0;

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var sql = new StringBuilder($"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.IncomingTable}");
        writeDueScheduledPredicate(cmd, sql, now, excluded);
        cmd.CommandText = sql.ToString();

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
    }

    // GH-6894. Two branches, each a range of the GH-6785 status-led recover index (status, owner_id, received_at): the
    // rows owned by any node, and the owned rows, filtered on their stale clock. No partial indexes here, so no stale
    // index either: one on the stale clock would hold every row of the inbox, the retained Handled ones included
    public async Task<IReadOnlyList<Envelope>> LoadRecoverableIncomingAsync(DateTimeOffset? staleBefore,
        Guid[] excluded, int limit, CancellationToken token)
    {
        if (HasDisposed) return [];

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var table = $"{SchemaName}.{DatabaseConstants.IncomingTable}";
        var sql = new StringBuilder(
            $"SELECT {DatabaseConstants.IncomingFields} FROM (SELECT {DatabaseConstants.IncomingFields} FROM {table}");
        writeUnownedIncomingPredicate(cmd, sql, excluded, "excluded");

        if (appliesInboxStaleTime(staleBefore))
        {
            sql.Append($" UNION ALL SELECT {DatabaseConstants.IncomingFields} FROM {table}");
            writeStaleOwnedIncomingPredicate(cmd, sql, excluded, "excluded_stale");
        }

        sql.Append($") FETCH FIRST {limit} ROWS ONLY");
        cmd.CommandText = sql.ToString();

        return await loadIncomingAsync(cmd, token);
    }

    public async Task<int> CountRecoverableIncomingAsync(DateTimeOffset? staleBefore, Guid[] excluded,
        CancellationToken token)
    {
        if (HasDisposed) return 0;

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("");

        var table = $"{SchemaName}.{DatabaseConstants.IncomingTable}";
        var sql = new StringBuilder($"SELECT (SELECT COUNT(*) FROM {table}");
        writeUnownedIncomingPredicate(cmd, sql, excluded, "excluded");
        sql.Append(")");

        if (appliesInboxStaleTime(staleBefore))
        {
            sql.Append($" + (SELECT COUNT(*) FROM {table}");
            writeStaleOwnedIncomingPredicate(cmd, sql, excluded, "excluded_stale");
            sql.Append(")");
        }

        sql.Append(" FROM DUAL");
        cmd.CommandText = sql.ToString();

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
    }

    // status = 'Scheduled' and execution_time <= :now [and id not in (:excluded)]
    private static void writeDueScheduledPredicate(OracleCommand cmd, StringBuilder sql, DateTimeOffset now,
        Guid[] excluded)
    {
        sql.Append(
            $" WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}' AND {DatabaseConstants.ExecutionTime} <= :now");
        addTimestamp(cmd, "now", now);
        writeExcluded(cmd, sql, excluded);
    }

    // Only when InboxStaleTime is set: the timestamp column is always there since 7.0 (GH-5193), unless
    // AlwaysProvisionOptionalSchemaObjects is off, in which case only with InboxStaleTime. A row owned by any node was
    // never claimed by a live request, so it is recoverable at once, and a row a node claimed is once its stale clock
    // runs out
    private bool appliesInboxStaleTime(DateTimeOffset? staleBefore)
    {
        return staleBefore.HasValue && _durability.InboxStaleTime.HasValue;
    }

    // status = 'Incoming' and owner_id = 0 [and id not in (:excluded)]
    private static void writeUnownedIncomingPredicate(OracleCommand cmd, StringBuilder sql, Guid[] excluded,
        string excludedName)
    {
        sql.Append(
            $" WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' AND {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode}");
        writeExcluded(cmd, sql, excluded, excludedName);
    }

    // status = 'Incoming' and owner_id <> 0 and timestamp <= <cutoff> [and id not in (:excluded)]
    private void writeStaleOwnedIncomingPredicate(OracleCommand cmd, StringBuilder sql, Guid[] excluded,
        string excludedName)
    {
        // GH-6823: on the database's clock, which writes the timestamp column. staleBefore only says to apply the
        // stale time
        sql.Append(
            $" WHERE {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' AND {DatabaseConstants.OwnerId} <> {TransportConstants.AnyNode} AND {DatabaseConstants.Timestamp} <= {CutoffSql(_durability.InboxStaleTime!.Value)}");
        writeExcluded(cmd, sql, excluded, excludedName);
    }

    private static void addTimestamp(OracleCommand cmd, string name, DateTimeOffset value)
    {
        cmd.Parameters.Add(new OracleParameter(name, OracleDbType.TimeStampTZ) { Value = value });
    }

    // One RAW(16) bind per excluded id. Only rows that already failed in this pass are excluded, and a step
    // stops once there are more than DurabilityPassContext.MaxExcludedIds of them, which keeps the list below
    // Oracle's 1,000 expression ceiling for an IN list. See GH-5035
    private static void writeExcluded(OracleCommand cmd, StringBuilder sql, Guid[] excluded,
        string name = "excluded")
    {
        if (excluded.Length == 0) return;

        sql.Append($" AND {DatabaseConstants.Id} NOT IN ({cmd.WithIdList(name, excluded)})");
    }

    private async Task<IReadOnlyList<Envelope>> loadIncomingAsync(OracleCommand cmd, CancellationToken token)
    {
        var envelopes = await cmd.FetchListAsync(OracleEnvelopeReader.IncomingPageReader(token), token);
        foreach (var envelope in envelopes) envelope.Store = this;

        return envelopes;
    }

    private sealed class DurabilityPassLock : IAsyncDisposable
    {
        private readonly OracleConnection _conn;
        private readonly OracleTransaction _tx;

        public DurabilityPassLock(OracleConnection conn, OracleTransaction tx)
        {
            _conn = conn;
            _tx = tx;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _tx.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                // Ending the session releases the row lock no matter what
                await _tx.DisposeAsync();
                await _conn.DisposeAsync();
            }
        }
    }
}
