using System.Data.Common;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using Weasel.Oracle;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RDBMS;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.Oracle;

internal partial class OracleMessageStore
{
    /// <summary>
    ///     GH-6306. ORA-00001, anywhere inside <paramref name="ex" />: an EF Core <c>SaveChangesAsync</c> wraps it
    ///     in a <c>DbUpdateException</c>
    /// </summary>
    public bool IsUniqueConstraintViolation(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is OracleException { Number: 1 }) return true;

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(IsUniqueConstraintViolation))
            {
                return true;
            }
        }

        return false;
    }

    public async Task StoreIncomingAsync(Envelope envelope)
    {
        var data = envelope.Status == EnvelopeStatus.Handled
            ? Array.Empty<byte>()
            : EnvelopeSerializer.Serialize(envelope);

        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"INSERT INTO {SchemaName}.{DatabaseConstants.IncomingTable} ({DatabaseConstants.IncomingFields}) " +
            "VALUES (:body, :id, :status, :ownerId, :executionTime, :attempts, :messageType, :receivedAt, :keepUntil, :groupId)");

        cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = data });
        cmd.With("id", envelope.Id);
        cmd.With("status", envelope.Status.ToString());
        cmd.With("ownerId", envelope.OwnerId);
        cmd.Parameters.Add(new OracleParameter("executionTime", OracleDbType.TimeStampTZ) { Value = (object?)envelope.ScheduledTime ?? DBNull.Value });
        cmd.With("attempts", envelope.Attempts);
        cmd.With("messageType", envelope.MessageType!);
        cmd.With("receivedAt", envelope.Destination?.ToString() ?? string.Empty);
        cmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = (object?)envelope.KeepUntil ?? DBNull.Value });
        cmd.Parameters.Add(new OracleParameter("groupId", OracleDbType.Varchar2) { Value = (object?)DatabaseConstants.StorableGroupId(envelope) ?? DBNull.Value });

        try
        {
            await cmd.ExecuteNonQueryAsync(_cancellation);
        }
        catch (OracleException e) when (e.Number == 1) // ORA-00001: unique constraint violated
        {
            throw new DuplicateIncomingEnvelopeException(envelope);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        if (envelopes.Count == 0) return;

        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        var tx = (OracleTransaction)await conn.BeginTransactionAsync(_cancellation);

        var hitDuplicate = false;

        foreach (var envelope in envelopes)
        {
            var data = envelope.Status == EnvelopeStatus.Handled
                ? Array.Empty<byte>()
                : EnvelopeSerializer.Serialize(envelope);

            await using var cmd = conn.CreateCommand(
                $"INSERT INTO {SchemaName}.{DatabaseConstants.IncomingTable} ({DatabaseConstants.IncomingFields}) " +
                "VALUES (:body, :id, :status, :ownerId, :executionTime, :attempts, :messageType, :receivedAt, :keepUntil, :groupId)");
            cmd.Transaction = tx;

            cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = data });
            cmd.With("id", envelope.Id);
            cmd.With("status", envelope.Status.ToString());
            cmd.With("ownerId", envelope.OwnerId);
            cmd.Parameters.Add(new OracleParameter("executionTime", OracleDbType.TimeStampTZ) { Value = (object?)envelope.ScheduledTime ?? DBNull.Value });
            cmd.With("attempts", envelope.Attempts);
            cmd.With("messageType", envelope.MessageType!);
            cmd.With("receivedAt", envelope.Destination?.ToString() ?? string.Empty);
            cmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = (object?)envelope.KeepUntil ?? DBNull.Value });
            cmd.Parameters.Add(new OracleParameter("groupId", OracleDbType.Varchar2) { Value = (object?)DatabaseConstants.StorableGroupId(envelope) ?? DBNull.Value });

            try
            {
                await cmd.ExecuteNonQueryAsync(_cancellation);
            }
            catch (OracleException e) when (e.Number == 1)
            {
                hitDuplicate = true;
                break;
            }
        }

        if (!hitDuplicate)
        {
            await tx.CommitAsync(_cancellation);
            await conn.CloseAsync();
            return;
        }

        // GH-5123. All or nothing, like every other RDBMS store. Oracle rolls back only the failed statement, so
        // this used to commit the rest of the batch and report just the duplicates. DurableReceiver then re-ran the
        // whole batch one envelope at a time, the committed ones read as duplicates of themselves, and they were
        // settled with the broker without ever being handled. Roll everything back, and let the per-envelope path
        // sort out which copy is new.
        await tx.RollbackAsync(_cancellation);
        await conn.CloseAsync();

        var duplicates = new List<Envelope>();
        foreach (var envelope in envelopes)
        {
            if (await ExistsAsync(envelope, _cancellation))
            {
                duplicates.Add(envelope);
            }
        }

        // No existing row means the duplicate is inside the batch itself; report the whole batch then
        throw new DuplicateIncomingEnvelopeException(duplicates.Count > 0 ? duplicates : envelopes);
    }

    public async Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        if (HasDisposed) return false;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellation);
        OracleCommand cmd;

        if (_durability.MessageIdentity == MessageIdentity.IdOnly)
        {
            cmd = conn.CreateCommand(
                $"SELECT COUNT(id) FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE id = :id");
            cmd.With("id", envelope.Id);
        }
        else
        {
            cmd = conn.CreateCommand(
                $"SELECT COUNT(id) FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :destination");
            cmd.With("id", envelope.Id);
            cmd.With("destination", envelope.Destination!.ToString());
        }

        var count = await cmd.ExecuteScalarAsync(cancellation);
        await conn.CloseAsync();

        return Convert.ToInt64(count) > 0;
    }

    public async Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;

        // Upsert, aligned with MessageDatabase<T>.RescheduleExistingEnvelopeForRetryAsync.
        // Try the same UPDATE shape ScheduleExecutionAsync uses; if no row exists
        // (ProcessInline retry #1, BufferedLocalQueue's scheduled-publish path) fall back
        // to an INSERT via StoreIncomingAsync. See #2823 for the unconditional-INSERT
        // failure mode this replaces in the SQL Server / Postgres providers.
        int rowsAffected;
        await using (var conn = await _dataSource.OpenConnectionAsync(_cancellation))
        {
            await using var cmd = conn.CreateCommand(
                $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET " +
                $"{DatabaseConstants.ExecutionTime} = :time, {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}', " +
                $"{DatabaseConstants.Attempts} = :attempts, {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode}, " +
                $"{DatabaseConstants.Body} = :body " +
                $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri AND {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}'");
            cmd.With("id", envelope.Id);
            cmd.Parameters.Add(new OracleParameter("time", OracleDbType.TimeStampTZ) { Value = envelope.ScheduledTime!.Value });
            cmd.With("attempts", envelope.Attempts);
            // GH-5312: rewrite the stored envelope so the headers the retry changed (the GH-4398 link) survive
            cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = EnvelopeSerializer.Serialize(envelope) });
            cmd.With("uri", envelope.Destination?.ToString() ?? string.Empty);
            rowsAffected = await cmd.ExecuteNonQueryAsync(_cancellation);
            await conn.CloseAsync();
        }

        if (rowsAffected == 0)
        {
            try
            {
                await StoreIncomingAsync(envelope);
            }
            catch (DuplicateIncomingEnvelopeException)
            {
                // GH-4216: the only row for this identity is a retained Handled one. The message already
                // completed, so a retry booked after the fact is discarded rather than executed again
            }
        }
    }

    public async Task ScheduleExecutionAsync(Envelope envelope)
    {
        // GH-4216: a Handled row is never resurrected by a late retry booking; see MessageDatabase<T>.ScheduleExecutionSql
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET " +
            $"{DatabaseConstants.ExecutionTime} = :time, {DatabaseConstants.Status} = '{EnvelopeStatus.Scheduled}', " +
            $"{DatabaseConstants.Attempts} = :attempts, {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode}, " +
            $"{DatabaseConstants.Body} = :body " +
            $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri AND {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}'");
        cmd.With("id", envelope.Id);
        cmd.Parameters.Add(new OracleParameter("time", OracleDbType.TimeStampTZ) { Value = envelope.ScheduledTime!.Value });
        cmd.With("attempts", envelope.Attempts);
        // GH-5312: rewrite the stored envelope so the headers the retry changed (the GH-4398 link) survive
        cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = EnvelopeSerializer.Serialize(envelope) });
        cmd.With("uri", envelope.Destination?.ToString() ?? string.Empty);
        var rowsAffected = await cmd.ExecuteNonQueryAsync(_cancellation);
        await conn.CloseAsync();

        // GH-5120: an update that matched nothing is a retry that will not run, unless the message already completed
        if (rowsAffected == 0)
        {
            InboxSchedulingLog.MatchedNothing(_logger, envelope);
        }
    }

    public async Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
            $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri");
        cmd.With("id", envelope.Id);
        cmd.With("uri", envelope.Destination?.ToString() ?? string.Empty);
        await cmd.ExecuteNonQueryAsync(_cancellation);
        await conn.CloseAsync();
    }

    public async Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        // GH-5410: never dead-letter work the inbox says is done. A handler transaction can commit on the server
        // and still fail on the client; the delete below then removed the Handled row that commit had written,
        // and a replay of the dead letter ran the committed work a second time
        if (envelope.Destination != null && await IsHandledAsync(envelope, _cancellation))
        {
            _logger.LogWarning(exception,
                "Envelope {EnvelopeId} at {Uri} was not moved to dead letter storage because the inbox already shows it handled",
                envelope.Id, envelope.Destination);
            return;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        var tx = (OracleTransaction)await conn.BeginTransactionAsync(_cancellation);

        // Delete from incoming. GH-6158: only this envelope's own row, the same identity clause as
        // DeleteIncomingEnvelopeAsync and MessageDatabase's dead-letter move. Matching on the id alone also deleted,
        // under MessageIdentity.IdAndDestination, the row of the same message received at another destination,
        // whose own handler might not have run yet. An envelope dead-lettered without a destination (GH-3166) still
        // matches on its id alone, as before
        await using var deleteCmd = conn.CreateCommand(envelope.Destination == null
            ? $"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE id = :id"
            : $"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable} WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri");
        deleteCmd.Transaction = tx;
        deleteCmd.BindByName = true;
        deleteCmd.With("id", envelope.Id);
        if (envelope.Destination != null)
        {
            deleteCmd.With("uri", envelope.Destination.ToString());
        }

        await deleteCmd.ExecuteNonQueryAsync(_cancellation);

        // GH-5209. Fingerprint before serializing, so the failure-group header travels inside the stored envelope
        var fingerprint = DeadLetterFingerprinting.Apply(_durability.DeadLetterFingerprinter, envelope, exception);

        // Insert into dead letters
        byte[] data;
        try
        {
            data = EnvelopeSerializer.Serialize(envelope);
        }
        catch
        {
            data = Array.Empty<byte>();
        }

        // GH-5209. A message replayed out of dead letter storage that failed again picks its replay history back
        // up from the history table the replay wrote
        var history = $"{SchemaName}.{DatabaseConstants.DeadLetterHistoryTable}";
        string historyOf(string column) => $"(SELECT h.{column} FROM {history} h WHERE h.id = :id)";

        var deadLetterFields =
            $"{DatabaseConstants.DeadLetterFields}, {DatabaseConstants.FailureGroup}, {DatabaseConstants.FailureTitle}, {DatabaseConstants.FailedAt}, {DatabaseConstants.SagaId}, {DatabaseConstants.Tag}, {DatabaseConstants.FirstFailedAt}, {DatabaseConstants.ReplayCount}, {DatabaseConstants.LastReplayedAt}";
        var deadLetterValues =
            ":id, :executionTime, :body, :messageType, :receivedAt, :source, :exceptionType, :exceptionMessage, :sentAt, :replayable, " +
            $":failureGroup, :failureTitle, :failedAt, :sagaId, :tag, COALESCE({historyOf(DatabaseConstants.FirstFailedAt)}, :failedAt), " +
            $"COALESCE({historyOf(DatabaseConstants.ReplayCount)}, 0), {historyOf(DatabaseConstants.LastReplayedAt)}";

        if (_durability.DeadLetterQueueExpirationEnabled)
        {
            deadLetterFields += ", " + DatabaseConstants.Expires;
            deadLetterValues += ", :expires";
        }

        await using var insertCmd = conn.CreateCommand(
            $"INSERT INTO {SchemaName}.{DatabaseConstants.DeadLetterTable} ({deadLetterFields}) " +
            $"VALUES ({deadLetterValues})");
        insertCmd.Transaction = tx;
        insertCmd.BindByName = true;

        insertCmd.With("id", envelope.Id);
        insertCmd.Parameters.Add(new OracleParameter("executionTime", OracleDbType.TimeStampTZ) { Value = (object?)envelope.ScheduledTime ?? DBNull.Value });
        insertCmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = data });
        insertCmd.With("messageType", envelope.MessageType ?? string.Empty);
        insertCmd.With("receivedAt", DatabasePersistence.DeadLetterReceivedAt(envelope));
        insertCmd.With("source", envelope.Source ?? string.Empty);
        insertCmd.With("exceptionType", exception.DeadLetterExceptionType() ?? string.Empty);
        insertCmd.With("exceptionMessage", exception.DeadLetterExceptionMessage() ?? string.Empty);
        insertCmd.Parameters.Add(new OracleParameter("sentAt", OracleDbType.TimeStampTZ) { Value = envelope.SentAt.ToUniversalTime() });
        insertCmd.With("replayable", 0); // Oracle stores bool as NUMBER(1)
        insertCmd.With("failureGroup", fingerprint.Group);
        insertCmd.With("failureTitle", fingerprint.Title);
        insertCmd.Parameters.Add(new OracleParameter("sagaId", OracleDbType.Varchar2)
            { Value = (object?)DatabasePersistence.DeadLetterSagaId(envelope) ?? DBNull.Value });
        insertCmd.Parameters.Add(new OracleParameter("tag", OracleDbType.Varchar2)
            { Value = (object?)DeadLetterQueueConstants.DeadLetterTagOf(envelope) ?? DBNull.Value });
        insertCmd.Parameters.Add(new OracleParameter("failedAt", OracleDbType.TimeStampTZ) { Value = _durability.Clock.GetUtcNow() });

        if (_durability.DeadLetterQueueExpirationEnabled)
        {
            var expiration = envelope.DeliverBy ?? _durability.Clock.GetUtcNow().Add(_durability.DeadLetterQueueExpiration);
            insertCmd.Parameters.Add(new OracleParameter("expires", OracleDbType.TimeStampTZ) { Value = expiration });
        }

        try
        {
            await insertCmd.ExecuteNonQueryAsync(_cancellation);
        }
        catch (OracleException e) when (e.Number == 1) // ORA-00001: unique constraint violated
        {
            // GH-6155. The dead letter is already there: a retried move whose first attempt committed, or the same
            // envelope dead-lettered twice. That is "already dead lettered", as MessageDatabase treats its own
            // duplicate key. Oracle rolls back only the failed statement, so the delete above is still part of the
            // transaction, and committing it retires the inbox row. Rethrowing here failed the move on every
            // attempt, and the receiver kept rescheduling a message that could never be retired
            _logger.LogDebug(
                "Envelope {EnvelopeId} at {Uri} was already in dead letter storage, so only its inbox row was removed",
                envelope.Id, envelope.Destination);
        }

        await tx.CommitAsync(_cancellation);
        await conn.CloseAsync();
    }

    public async Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.Attempts} = :attempts " +
            $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri");
        cmd.With("attempts", envelope.Attempts);
        cmd.With("id", envelope.Id);
        cmd.With("uri", envelope.Destination?.ToString() ?? string.Empty);
        await cmd.ExecuteNonQueryAsync(_cancellation);
        await conn.CloseAsync();
    }

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope)
    {
        return MarkIncomingEnvelopeAsHandledAsync([envelope]);
    }

    /// <summary>
    /// GH-3581: the generic <see cref="IMessageDatabase"/> default binds the envelope id as
    /// <c>DbType.Guid</c>, which ODP.NET rejects against a <c>RAW(16)</c> column with "Value does not
    /// fall within the expected range". Oracle's id columns are <c>RAW(16)</c>, so this override casts to
    /// the concrete <see cref="OracleConnection"/> and lets <c>Weasel.Oracle</c>'s <c>With</c> bind the
    /// Guid as <c>byte[]</c> — exactly what <see cref="StoreIncomingAsync(DbTransaction, Envelope[])"/> and
    /// <see cref="MarkIncomingEnvelopeAsHandledAsync(Envelope)"/> already do. Runs inside the caller's EF
    /// Core transaction, so the durable-inbox mark-as-handled stays part of the application's commit.
    /// Matches the whole inbox identity (id and received_at), like the other mark-as-handled statements in
    /// this store.
    /// </summary>
    /// <remarks>
    /// GH-5429: carries the GH-5423 fence that <c>MessageDatabase&lt;T&gt;</c> has. The UPDATE leaves a Handled row
    /// alone, and when it changed nothing and a Handled row is there, another execution already finished this
    /// message: a node ejected as stale that resumed after its rows were recovered and handled elsewhere. That
    /// throws <see cref="DuplicateIncomingEnvelopeException"/> so the caller's transaction rolls back instead of
    /// committing the work twice. A missing row passes, as before, and so does eager idempotency, whose own
    /// Handled row this execution wrote earlier.
    /// </remarks>
    public async Task MarkIncomingEnvelopeAsHandledInTransactionAsync(DbConnection conn, DbTransaction? tx,
        Envelope envelope, DateTimeOffset keepUntil, CancellationToken cancellation)
    {
        var oracle = (OracleConnection)conn;
        var uri = envelope.Destination?.ToString() ?? string.Empty;

        int updated;
        await using (var cmd = oracle.CreateCommand(
                         $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET " +
                         $"{DatabaseConstants.Status} = '{EnvelopeStatus.Handled}', {DatabaseConstants.KeepUntil} = :keepUntil, {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode} " +
                         $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri AND {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}'"))
        {
            if (tx != null)
            {
                cmd.Transaction = (OracleTransaction)tx;
            }

            cmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = keepUntil });
            cmd.With("id", envelope.Id);
            cmd.With("uri", uri);
            updated = await cmd.ExecuteNonQueryAsync(cancellation);
        }

        if (updated > 0 || envelope.Status == EnvelopeStatus.Handled) return;

        await using var check = oracle.CreateCommand(
            $"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
            $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri AND {DatabaseConstants.Status} = '{EnvelopeStatus.Handled}'");
        if (tx != null)
        {
            check.Transaction = (OracleTransaction)tx;
        }

        check.With("id", envelope.Id);
        check.With("uri", uri);

        if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellation)) > 0)
        {
            throw new DuplicateIncomingEnvelopeException(envelope);
        }
    }

    /// <summary>
    /// GH-6781. One statement per destination and per 1,000 ids (Oracle's limit on an IN list), where this used to
    /// be a round trip per envelope. Like the other stores it carries the GH-5423 guard, so a row another execution
    /// already marked keeps its keep_until, and a mark that loses a deadlock (ORA-00060) is tried again. Each
    /// statement commits on its own, which the guard makes safe to repeat.
    ///
    /// GH-6782: keep_until is now + KeepAfterMessageHandling, as on every other store. It was the envelope's own
    /// KeepUntil, which is null for an ordinary durable receive, and the expired-handled cleanup never matches a
    /// null keep_until, so handled rows stayed in the inbox for good.
    /// </summary>
    public async Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        if (envelopes.Count == 0) return;

        var keepUntil = _durability.Clock.GetUtcNow().Add(_durability.KeepAfterMessageHandling);

        await MarkAsHandledDeadlockRetry.ExecuteAsync(envelopes.Count, Name,
            () => markIncomingAsHandledAsync(envelopes, keepUntil), isDeadlock, _logger, _cancellation);
    }

    // The most entries Oracle takes in one IN list (ORA-01795)
    internal const int MaximumIdsPerMarkStatement = 1000;

    private static bool isDeadlock(Exception exception) => exception is OracleException { Number: 60 };

    private async Task markIncomingAsHandledAsync(IReadOnlyList<Envelope> envelopes, DateTimeOffset keepUntil)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        foreach (var group in envelopes.GroupBy(x => x.Destination?.ToString() ?? string.Empty))
        {
            var atDestination = group.ToList();
            for (var start = 0; start < atDestination.Count; start += MaximumIdsPerMarkStatement)
            {
                var count = Math.Min(MaximumIdsPerMarkStatement, atDestination.Count - start);

                var ids = idPlaceholders(count);

                await using var cmd = conn.CreateCommand(
                    $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET " +
                    $"{DatabaseConstants.Status} = '{EnvelopeStatus.Handled}', {DatabaseConstants.KeepUntil} = :keepUntil, {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode} " +
                    $"WHERE {DatabaseConstants.ReceivedAt} = :uri AND {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}' AND id IN ({ids})");
                cmd.BindByName = true;
                cmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = keepUntil });
                cmd.With("uri", group.Key);
                for (var i = 0; i < count; i++)
                {
                    cmd.With("id" + i, atDestination[start + i].Id);
                }

                await cmd.ExecuteNonQueryAsync(_cancellation);
            }
        }

        await conn.CloseAsync();
    }

    public async Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET " +
            $"{DatabaseConstants.OwnerId} = 0 " +
            // GH-4739: see MessageDatabase.ReleaseIncomingAsync. Oracle's owner index is unfiltered, so the
            // extra clause buys nothing here, but keeping the statement identical to the portable one means
            // the next person does not have to wonder which of the two is right.
            $"WHERE {DatabaseConstants.OwnerId} = :ownerId AND {DatabaseConstants.OwnerId} <> 0 AND {DatabaseConstants.ReceivedAt} = :uri");
        cmd.With("ownerId", ownerId);
        cmd.With("uri", receivedAt.ToString());
        await cmd.ExecuteNonQueryAsync(_cancellation);
        await conn.CloseAsync();
    }

    public async Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"SELECT {DatabaseConstants.IncomingFields} FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
            $"WHERE owner_id = {TransportConstants.AnyNode} AND status = '{EnvelopeStatus.Incoming}' AND {DatabaseConstants.ReceivedAt} = :address " +
            $"FETCH FIRST :limit ROWS ONLY");
        cmd.With("address", listenerAddress.ToString());
        cmd.With("limit", limit);

        var list = await cmd.FetchListAsync(OracleEnvelopeReader.IncomingPageReader(), _cancellation);
        await conn.CloseAsync();
        return list;
    }

    // GH-7132. See MessageDatabase.FindOwnersOfIncomingAsync
    public async Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        if (HasDisposed) return [];

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand(
            $"SELECT DISTINCT {DatabaseConstants.OwnerId} FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
            $"WHERE {DatabaseConstants.OwnerId} <> 0 AND status = '{EnvelopeStatus.Incoming}' AND {DatabaseConstants.ReceivedAt} = :address");
        cmd.With("address", receivedAt.ToString());

        var owners = new List<int>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                owners.Add(Convert.ToInt32(reader.GetValue(0)));
            }
        }

        await conn.CloseAsync();
        return owners;
    }

    public Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return reassignIncomingAsync(ownerId, incoming, null);
    }

    public Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return reassignIncomingAsync(TransportConstants.AnyNode, incoming, ownerId);
    }

    // GH-7151
    public Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        return reassignIncomingAsync(toOwnerId, incoming, fromOwnerId);
    }

    // With onlyFrom, only the envelopes that node still owns
    private async Task reassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming, int? onlyFrom)
    {
        if (incoming.Count == 0) return;

        // GH-5022: a node claiming rows restarts their stale clock; releasing them to any node does not need to
        var restartClock = ownerId == TransportConstants.AnyNode ? string.Empty : restartIncomingStaleClock;

        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        var tx = (OracleTransaction)await conn.BeginTransactionAsync(_cancellation);

        foreach (var envelope in incoming)
        {
            // GH-6783: the whole inbox identity, as every other inbox statement here and the shared
            // MessageDatabase form. Matching on the id alone, under IdAndDestination, released another
            // destination's copy of a fanned-out message that a node was running, and recovery ran it again
            await using var cmd = conn.CreateCommand(
                $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.OwnerId} = :owner{restartClock} " +
                $"WHERE id = :id AND {DatabaseConstants.ReceivedAt} = :uri" +
                (onlyFrom.HasValue ? $" AND {DatabaseConstants.OwnerId} = :onlyFrom" : string.Empty));
            cmd.BindByName = true;
            cmd.Transaction = tx;
            cmd.With("owner", ownerId);
            if (onlyFrom.HasValue) cmd.With("onlyFrom", onlyFrom.Value);
            cmd.With("id", envelope.Id);
            cmd.With("uri", envelope.Destination?.ToString() ?? string.Empty);
            await cmd.ExecuteNonQueryAsync(_cancellation);
        }

        await tx.CommitAsync(_cancellation);
        await conn.CloseAsync();
    }

    /// <summary>
    /// GH-6780. A page of recovered inbox rows claimed in two statements per destination and per 1,000 ids, where it
    /// was one UPDATE per envelope: lock the rows that are still globally owned and Incoming with FOR UPDATE SKIP
    /// LOCKED, then take exactly those. GH-5073's contract holds, because only the locked rows are returned and they
    /// can no longer change under this transaction; SKIP LOCKED never waits, so two claims cannot deadlock.
    /// </summary>
    public async Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        if (incoming.Count == 0) return Array.Empty<Envelope>();

        var won = new HashSet<(Guid Id, string Destination)>();
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var tx = (OracleTransaction)await conn.BeginTransactionAsync(_cancellation);

        // GH-5073: one total claim order
        foreach (var group in DatabasePersistence.InClaimOrder(incoming).GroupBy(x => x.Destination!.ToString()))
        {
            var atDestination = group.ToList();
            for (var start = 0; start < atDestination.Count; start += MaximumIdsPerMarkStatement)
            {
                var count = Math.Min(MaximumIdsPerMarkStatement, atDestination.Count - start);

                var locked = new List<Guid>(count);
                await using (var select = conn.CreateCommand(
                                 $"SELECT id FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
                                 $"WHERE {DatabaseConstants.ReceivedAt} = :destination " +
                                 $"AND {DatabaseConstants.OwnerId} = {TransportConstants.AnyNode} " +
                                 $"AND {DatabaseConstants.Status} = '{EnvelopeStatus.Incoming}' " +
                                 $"AND id IN ({idPlaceholders(count)}) FOR UPDATE SKIP LOCKED"))
                {
                    select.BindByName = true;
                    select.Transaction = tx;
                    select.With("destination", group.Key);
                    for (var i = 0; i < count; i++) select.With("id" + i, atDestination[start + i].Id);

                    await using var reader = await select.ExecuteReaderAsync(_cancellation);
                    while (await reader.ReadAsync(_cancellation))
                    {
                        locked.Add(OracleEnvelopeReader.ReadGuid(reader, 0));
                    }
                }

                if (locked.Count == 0) continue;

                await using (var update = conn.CreateCommand(
                                 $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} " +
                                 $"SET {DatabaseConstants.OwnerId} = :owner{restartIncomingStaleClock} " +
                                 $"WHERE {DatabaseConstants.ReceivedAt} = :destination AND id IN ({idPlaceholders(locked.Count)})"))
                {
                    update.BindByName = true;
                    update.Transaction = tx;
                    update.With("owner", ownerId);
                    update.With("destination", group.Key);
                    for (var i = 0; i < locked.Count; i++) update.With("id" + i, locked[i]);
                    await update.ExecuteNonQueryAsync(_cancellation);
                }

                foreach (var id in locked) won.Add((id, group.Key));
            }
        }

        await tx.CommitAsync(_cancellation);

        var claimed = new List<Envelope>(won.Count);
        foreach (var envelope in incoming)
        {
            if (!won.Remove((envelope.Id, envelope.Destination!.ToString()))) continue;
            envelope.OwnerId = ownerId;
            claimed.Add(envelope);
        }

        return claimed;
    }

    private static string idPlaceholders(int count)
    {
        var ids = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) ids.Append(", ");
            ids.Append(":id").Append(i);
        }

        return ids.ToString();
    }

    // IMessageDatabase
    public async Task StoreIncomingAsync(DbTransaction tx, Envelope[] envelopes)
    {
        var duplicates = new List<Envelope>();

        foreach (var envelope in envelopes)
        {
            var data = envelope.Status == EnvelopeStatus.Handled
                ? Array.Empty<byte>()
                : EnvelopeSerializer.Serialize(envelope);

            await using var cmd = ((OracleConnection)tx.Connection!).CreateCommand(
                $"INSERT INTO {SchemaName}.{DatabaseConstants.IncomingTable} ({DatabaseConstants.IncomingFields}) " +
                "VALUES (:body, :id, :status, :ownerId, :executionTime, :attempts, :messageType, :receivedAt, :keepUntil, :groupId)");
            cmd.Transaction = (OracleTransaction)tx;

            cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = data });
            cmd.With("id", envelope.Id);
            cmd.With("status", envelope.Status.ToString());
            cmd.With("ownerId", envelope.OwnerId);
            cmd.Parameters.Add(new OracleParameter("executionTime", OracleDbType.TimeStampTZ) { Value = (object?)envelope.ScheduledTime ?? DBNull.Value });
            cmd.With("attempts", envelope.Attempts);
            cmd.With("messageType", envelope.MessageType!);
            cmd.With("receivedAt", envelope.Destination?.ToString() ?? string.Empty);
            cmd.Parameters.Add(new OracleParameter("keepUntil", OracleDbType.TimeStampTZ) { Value = (object?)envelope.KeepUntil ?? DBNull.Value });
            cmd.Parameters.Add(new OracleParameter("groupId", OracleDbType.Varchar2) { Value = (object?)DatabaseConstants.StorableGroupId(envelope) ?? DBNull.Value });

            try
            {
                await cmd.ExecuteNonQueryAsync(_cancellation);
            }
            catch (OracleException e) when (e.Number == 1)
            {
                duplicates.Add(envelope);
            }
        }

        if (duplicates.Count > 0)
        {
            throw new DuplicateIncomingEnvelopeException(duplicates);
        }
    }
}
