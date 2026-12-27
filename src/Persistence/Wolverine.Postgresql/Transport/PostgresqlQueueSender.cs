using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Sending;

namespace Wolverine.Postgresql.Transport;

internal interface IPostgresqlQueueSender : ISender
{
    Task ScheduleRetryAsync(Envelope envelope, CancellationToken cancellationToken);
}

internal class PostgresqlQueueSender : IPostgresqlQueueSender
{
    private readonly PostgresqlQueue _queue;
    private readonly NpgsqlDataSource _dataSource;

    private readonly string _moveFromOutgoingToQueueSql;
    private readonly string _moveFromOutgoingToScheduledSql;
    private readonly string _moveOrWriteToQueueTableSql;
    private readonly string _moveOrWriteToScheduledTableSql;
    private readonly string _writeDirectlyToQueueTableSql;
    private readonly string _writeDirectlyToTheScheduledTable;
    private readonly string _schemaName;
    private readonly string _quotedStorageSchemaName;
    private readonly ILogger? _logger;
    private readonly string _queueNotificationKey;

    // Strictly for testing
    public PostgresqlQueueSender(PostgresqlQueue queue) : this(queue, queue.DataSource, null)
    {
        Destination = queue.Uri;
    }

    public PostgresqlQueueSender(PostgresqlQueue queue, NpgsqlDataSource dataSource, string? databaseName,
        ILogger? logger = null)
    {
        _queue = queue;
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _logger = logger;
        _queueNotificationKey = PostgresqlQueueNotification.Key(queue);

        Destination = PostgresqlQueue.ToUri(queue.Name, databaseName);

        _schemaName = queue.Parent.TransportSchemaName;
        _quotedStorageSchemaName = queue.Parent.MessageStorageSchemaName.QuoteIdentifier();
        var quotedStorageSchema = _quotedStorageSchemaName;
        _moveFromOutgoingToQueueSql = $@"
INSERT into {queue.QueueTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil})
SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.DeliverBy}
FROM
    {quotedStorageSchema}.{DatabaseConstants.OutgoingTable}
WHERE {DatabaseConstants.Id} = :id;
DELETE FROM {quotedStorageSchema}.{DatabaseConstants.OutgoingTable} WHERE {DatabaseConstants.Id} = :id;
";

        _moveFromOutgoingToScheduledSql = $@"
INSERT into {queue.ScheduledTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.ExecutionTime}, {DatabaseConstants.KeepUntil})
SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, :time, {DatabaseConstants.DeliverBy}
FROM
    {quotedStorageSchema}.{DatabaseConstants.OutgoingTable}
WHERE {DatabaseConstants.Id} = :id;
DELETE FROM {quotedStorageSchema}.{DatabaseConstants.OutgoingTable} WHERE {DatabaseConstants.Id} = :id;
";

        // GH-5107. The envelope's outbox row may exist even though WasPersistedInOutbox is false: the Marten
        // and EF Core outboxes write it through their own unit of work, and outbox recovery reads it back
        // without the flag. Take the row out of the outbox in the same statement that puts the envelope on
        // the queue, so a node dying in between can't leave a row behind for recovery to send again. With
        // no outbox row, this is the plain insert.
        _moveOrWriteToQueueTableSql = $@"
WITH moved AS (
    DELETE FROM {quotedStorageSchema}.{DatabaseConstants.OutgoingTable} WHERE {DatabaseConstants.Id} = :id
    RETURNING {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.DeliverBy}
)
INSERT into {queue.QueueTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil})
SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.DeliverBy} FROM moved
UNION ALL
SELECT :id, :body, :type, :expires WHERE NOT EXISTS (SELECT 1 FROM moved)
ON CONFLICT ({DatabaseConstants.Id}) DO NOTHING;
".Trim();

        _moveOrWriteToScheduledTableSql = $@"
WITH moved AS (
    DELETE FROM {quotedStorageSchema}.{DatabaseConstants.OutgoingTable} WHERE {DatabaseConstants.Id} = :id
    RETURNING {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.DeliverBy}
)
INSERT into {queue.ScheduledTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.ExecutionTime}, {DatabaseConstants.KeepUntil})
SELECT {DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, :time, {DatabaseConstants.DeliverBy} FROM moved
UNION ALL
SELECT :id, :body, :type, :time, :expires WHERE NOT EXISTS (SELECT 1 FROM moved)
ON CONFLICT ({DatabaseConstants.Id})
DO UPDATE SET {DatabaseConstants.Body} = excluded.{DatabaseConstants.Body}, {DatabaseConstants.MessageType} = excluded.{DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil} = excluded.{DatabaseConstants.KeepUntil}, {DatabaseConstants.ExecutionTime} = excluded.{DatabaseConstants.ExecutionTime};
".Trim();

        _writeDirectlyToQueueTableSql =
            $@"insert into {queue.QueueTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil}) values (:id, :body, :type, :expires)";

        _writeDirectlyToTheScheduledTable = $@"
insert into {queue.ScheduledTable.Identifier} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.MessageType}, {DatabaseConstants.KeepUntil}, {DatabaseConstants.ExecutionTime})
values (:id, :body, :type, :expires, :time)
ON CONFLICT ({DatabaseConstants.Id})
DO UPDATE SET {DatabaseConstants.Body} = :body, {DatabaseConstants.MessageType} = :type, {DatabaseConstants.KeepUntil} = :expires, {DatabaseConstants.ExecutionTime} = :time;
".Trim();


    }

    public bool SupportsNativeScheduledSend => true;
    public Uri Destination { get; private set; }

    public async Task<bool> PingAsync()
    {
        try
        {
            await _queue.CheckAsync();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task ScheduleMessageAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await scheduleMessageAsync(envelope, cancellationToken, conn);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task ScheduleRetryAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        // GH-5426. The retry is fenced on the inbox row's owner. A node ejected as stale while it held the envelope in
        // memory resumes and fails it again after another node has recovered the row; unfenced, it deleted whatever
        // inbox row the other execution held for the id and wrote a second scheduled copy, and both copies ran the
        // retry. The scheduled row is written only if this node's inbox row was deleted, in the same transaction.
        // Only the durable receiver calls this, and every envelope it holds from a database queue has an inbox row
        // owned by this node -- the durable pop, inbox recovery and dead letter replay all write one -- so the fence
        // does not depend on WasPersistedInInbox, which the pop does not set.
        var owner = _queue.Parent.Store?.Durability.AssignedNodeNumber;

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);

            var delete = $"delete from {_quotedStorageSchemaName}.{DatabaseConstants.IncomingTable} where id = :id";
            if (owner.HasValue) delete += $" and {DatabaseConstants.OwnerId} = :owner";

            await using (var deleteCmd = conn.CreateCommand(delete).With("id", envelope.Id))
            {
                if (owner.HasValue) deleteCmd.With("owner", owner.Value);
                deleteCmd.Transaction = tx;

                if (await deleteCmd.ExecuteNonQueryAsync(cancellationToken) == 0 && owner.HasValue)
                {
                    _logger?.LogInformation(
                        "Discarding the scheduled retry of envelope {EnvelopeId} at {Uri}: its inbox row is no longer owned by node {NodeNumber}, so another execution has it",
                        envelope.Id, Destination, owner.Value);
                    await tx.RollbackAsync(cancellationToken);
                    return;
                }
            }

            await using (var scheduleCmd = conn.CreateCommand(_writeDirectlyToTheScheduledTable)
                             .With("id", envelope.Id)
                             .With("body", EnvelopeSerializer.Serialize(envelope))
                             .With("type", envelope.MessageType!)
                             .With("expires", envelope.DeliverBy!)
                             .With("time", envelope.ScheduledTime!))
            {
                scheduleCmd.Transaction = tx;
                await scheduleCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async ValueTask SendAsync(Envelope envelope)
    {
        if (_queue.Mode == EndpointMode.Durable && envelope.WasPersistedInOutbox)
        {
            if (envelope.IsScheduledForLater(_queue.Parent.Clock.GetUtcNow()))
            {
                await MoveFromOutgoingToScheduledAsync(envelope, CancellationToken.None);
            }
            else
            {
                await MoveFromOutgoingToQueueAsync(envelope, CancellationToken.None);
            }
        }
        else if (_queue.Mode == EndpointMode.Durable)
        {
            await MoveOrWriteToQueueAsync(envelope, CancellationToken.None);
        }
        else
        {
            await SendAsync(envelope, CancellationToken.None);
        }

        // GH-7020. A slot this node has just taken counts its writes to the slot's queue while it catches up
        _queue.GlobalPartitionCatchUp?.Written(envelope);
    }

    /// <summary>
    ///     GH-5107. Puts an envelope on the queue (or the scheduled table) and deletes its outbox row, if it has
    ///     one, in a single statement
    /// </summary>
    public async Task MoveOrWriteToQueueAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            if (envelope.IsScheduledForLater(_queue.Parent.Clock.GetUtcNow()))
            {
                await conn.CreateCommand(_moveOrWriteToScheduledTableSql)
                    .With("id", envelope.Id)
                    .With("body", EnvelopeSerializer.Serialize(envelope))
                    .With("type", envelope.MessageType!)
                    .With("expires", envelope.DeliverBy!)
                    .With("time", envelope.ScheduledTime!)
                    .ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await conn.CreateCommand(_moveOrWriteToQueueTableSql)
                    .With("id", envelope.Id)
                    .With("body", EnvelopeSerializer.Serialize(envelope))
                    .With("type", envelope.MessageType!)
                    .With("expires", envelope.DeliverBy!)
                    .ExecuteNonQueryAsync(cancellationToken);

                await publishQueueNotificationAsync(conn, cancellationToken);
            }
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task MoveFromOutgoingToQueueAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            var count = await conn.CreateCommand(_moveFromOutgoingToQueueSql)
                .With("id", envelope.Id)
                .ExecuteNonQueryAsync(cancellationToken);

            if (count == 0) throw new InvalidOperationException("No matching outgoing envelope");

            await publishQueueNotificationAsync(conn, cancellationToken);
        }
        catch (NpgsqlException e)
        {
            // Idempotent on a duplicate send. Match on the SQLSTATE unique-violation code (23505)
            // rather than the localized message text.
            if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) return;
            throw;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task MoveFromOutgoingToScheduledAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        if (!envelope.ScheduledTime.HasValue)
            throw new InvalidOperationException("This envelope has no scheduled time");

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        try
        {
            var count = await conn.CreateCommand(_moveFromOutgoingToScheduledSql)
                .With("id", envelope.Id)
                .With("time", envelope.ScheduledTime!.Value)
                .ExecuteNonQueryAsync(cancellationToken);

            if (count == 0) throw new InvalidOperationException($"No matching outgoing envelope for {envelope}");
        }
        catch (NpgsqlException e)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                await conn.CreateCommand(
                        $"delete from {_quotedStorageSchemaName}.{DatabaseConstants.OutgoingTable} where id = @id")
                    .With("id", envelope.Id)
                    .ExecuteNonQueryAsync(cancellationToken);

                return;
            }
            throw;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task SendAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            if (envelope.IsScheduledForLater(_queue.Parent.Clock.GetUtcNow()))
            {
                await scheduleMessageAsync(envelope, cancellationToken, conn);
            }
            else
            {
                try
                {
                    await conn.CreateCommand(_writeDirectlyToQueueTableSql)
                        .With("id", envelope.Id)
                        .With("body", EnvelopeSerializer.Serialize(envelope))
                        .With("type", envelope.MessageType!)
                        .With("expires", envelope.DeliverBy!)
                        .ExecuteNonQueryAsync(cancellationToken);

                    await publishQueueNotificationAsync(conn, cancellationToken);
                }
                catch (NpgsqlException e)
                {
                    // Making this idempotent, but optimistically
                    if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) return;
                    throw;
                }
            }
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private async Task scheduleMessageAsync(Envelope envelope, CancellationToken cancellationToken, NpgsqlConnection conn)
    {
        await conn.CreateCommand(_writeDirectlyToTheScheduledTable)
            .With("id", envelope.Id)
            .With("body", EnvelopeSerializer.Serialize(envelope))
            .With("type", envelope.MessageType!)
            .With("expires", envelope.DeliverBy!)
            .With("time", envelope.ScheduledTime!)
            .ExecuteNonQueryAsync(cancellationToken);
    }

    private Task publishQueueNotificationAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        return _queue.Parent.EnableQueueNotifications
            ? PostgresqlQueueNotification.PublishAsync(connection, _queueNotificationKey, _logger, cancellationToken)
            : Task.CompletedTask;
    }
}
