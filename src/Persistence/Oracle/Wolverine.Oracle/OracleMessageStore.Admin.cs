using JasperFx;
using JasperFx.Core;
using Oracle.ManagedDataAccess.Client;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Oracle;
using Wolverine.Logging;
using Wolverine.Oracle.Util;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;

namespace Wolverine.Oracle;

internal partial class OracleMessageStore
{
    // IMessageStoreAdmin
    public async Task ClearAllAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        var tables = new List<string>
        {
            DatabaseConstants.IncomingTable,
            DatabaseConstants.OutgoingTable,
            DatabaseConstants.DeadLetterTable,
            // GH-5209
            DatabaseConstants.DeadLetterHistoryTable
        };

        if (_settings.Role == MessageStoreRole.Main)
        {
            tables.Add(DatabaseConstants.AgentRestrictionsTableName);
            tables.Add(DatabaseConstants.NodeRecordTableName);

            // GH-6954. A surviving registry row would have a later test load, or refuse to declare, an actor of an
            // earlier one
            if (Actors.Enabled)
            {
                tables.Add(DatabaseConstants.ActorRemindersTableName);
                tables.Add(DatabaseConstants.ActorsTableName);
                tables.Add(DatabaseConstants.ActorLayoutsTableName); // GH-6946
            }
        }

        foreach (var tableName in tables)
        {
            try
            {
                await using var cmd = conn.CreateCommand($"DELETE FROM {SchemaName}.{tableName}");
                await cmd.ExecuteNonQueryAsync(_cancellation);
            }
            catch (OracleException e) when (e.Number == 942)
            {
                // Table doesn't exist yet, ignore
            }
        }

        await conn.CloseAsync();
    }

    public async Task RebuildAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        // Drop all tables first (CASCADE CONSTRAINTS handles FK dependencies)
        var objects = AllObjects().ToArray();
        foreach (var obj in objects.Reverse())
        {
            try
            {
                await using var dropCmd = conn.CreateCommand(
                    $"DROP TABLE {obj.Identifier.QualifiedName} CASCADE CONSTRAINTS");
                await dropCmd.ExecuteNonQueryAsync(_cancellation);
            }
            catch (OracleException e) when (e.Number == 942) // ORA-00942: table or view does not exist
            {
                // OK - table doesn't exist yet
            }
        }

        // Also drop the lock table
        try
        {
            await using var dropLocks = conn.CreateCommand(
                $"DROP TABLE {SchemaName}.{Schema.LockTable.TableName} CASCADE CONSTRAINTS");
            await dropLocks.ExecuteNonQueryAsync(_cancellation);
        }
        catch (OracleException e) when (e.Number == 942)
        {
            // OK
        }

        // Now recreate all tables
        foreach (var obj in objects)
        {
            // The Oracle builder, not the default one: ODP.NET will not execute several statements
            // from one command, and Oracle's Table registers six introspection queries as of Weasel
            // 9.25 (weasel#474). DbCommandBuilder.StartNewCommand is a no-op, so the default builder
            // runs them together and Oracle rejects the batch with ORA-03048.
            var builder = new OracleMigrator().CreateCommandBuilder(conn);
            var migration = await SchemaMigration.DetermineAsync(conn, builder, _cancellation, obj);
            if (migration.Difference != SchemaPatchDifference.None)
            {
                try
                {
                    await new OracleMigrator().ApplyAllAsync(conn, migration, AutoCreate.CreateOrUpdate, ct: _cancellation);
                }
                catch (OracleException e) when (e.Number is 955 or 2275 or 1408)
                {
                    // ORA-00955: name already used by existing object
                    // ORA-02275: referential constraint already exists
                    // ORA-01408: such column list already indexed
                }
            }
        }

        await conn.CloseAsync();
    }

    public async Task<PersistedCounts> FetchCountsAsync()
    {
        var counts = new PersistedCounts();

        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        // Incoming counts by status
        await using var statusCmd = conn.CreateCommand(
            $"SELECT status, COUNT(*) FROM {SchemaName}.{DatabaseConstants.IncomingTable} GROUP BY status");
        await using (var reader = await statusCmd.ExecuteReaderAsync(_cancellation))
        {
            while (await reader.ReadAsync(_cancellation))
            {
                var status = Enum.Parse<EnvelopeStatus>(await reader.GetFieldValueAsync<string>(0, _cancellation));
                var count = await reader.GetFieldValueAsync<decimal>(1, _cancellation);

                if (status == EnvelopeStatus.Incoming) counts.Incoming = (int)count;
                else if (status == EnvelopeStatus.Handled) counts.Handled = (int)count;
                else if (status == EnvelopeStatus.Scheduled) counts.Scheduled = (int)count;
            }
        }

        // Outgoing count
        await using var outCmd = conn.CreateCommand(
            $"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.OutgoingTable}");
        var outCount = await outCmd.ExecuteScalarAsync(_cancellation);
        counts.Outgoing = Convert.ToInt32(outCount);

        // Dead letter count
        await using var deadCmd = conn.CreateCommand(
            $"SELECT COUNT(*) FROM {SchemaName}.{DatabaseConstants.DeadLetterTable}");
        var deadCount = await deadCmd.ExecuteScalarAsync(_cancellation);
        counts.DeadLetter = Convert.ToInt32(deadCount);

        await conn.CloseAsync();
        return counts;
    }

    // GH-5671. Grouped in the database, so only distinct type names travel back
    public async Task<IReadOnlyList<StoredMessageTypeCount>?> FetchStoredMessageTypesAsync(CancellationToken token)
    {
        var counts = new List<StoredMessageTypeCount>();

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            await using (var incoming = conn.CreateCommand(
                             $"SELECT {DatabaseConstants.MessageType}, {DatabaseConstants.Status}, COUNT(*) FROM {SchemaName}.{DatabaseConstants.IncomingTable} " +
                             $"WHERE {DatabaseConstants.Status} <> '{EnvelopeStatus.Handled}' " +
                             $"GROUP BY {DatabaseConstants.MessageType}, {DatabaseConstants.Status}"))
            {
                await using var reader = await incoming.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (await reader.IsDBNullAsync(0, token)) continue;

                    var location = reader.GetString(1) == EnvelopeStatus.Scheduled.ToString()
                        ? StoredMessageLocation.Scheduled
                        : StoredMessageLocation.Incoming;
                    counts.Add(new StoredMessageTypeCount(reader.GetString(0), location,
                        Convert.ToInt64(reader.GetValue(2))));
                }
            }

            await using (var deadLetters = conn.CreateCommand(
                             $"SELECT {DatabaseConstants.MessageType}, COUNT(*) FROM {SchemaName}.{DatabaseConstants.DeadLetterTable} " +
                             $"WHERE {DatabaseConstants.ArchivedAt} IS NULL GROUP BY {DatabaseConstants.MessageType}"))
            {
                await using var reader = await deadLetters.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    if (await reader.IsDBNullAsync(0, token)) continue;

                    counts.Add(new StoredMessageTypeCount(reader.GetString(0), StoredMessageLocation.DeadLetter,
                        Convert.ToInt64(reader.GetValue(1))));
                }
            }

            // GH-7095. Oracle has kept actor reminders since GH-6954
            if (Actors.Enabled)
            {
                await using var reminders = conn.CreateCommand(
                    $"SELECT {DatabaseConstants.ReminderMessageType}, COUNT(*) FROM {SchemaName}.{DatabaseConstants.ActorRemindersTableName} " +
                    $"GROUP BY {DatabaseConstants.ReminderMessageType}");
                await using var reader = await reminders.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    counts.Add(new StoredMessageTypeCount(reader.GetString(0), StoredMessageLocation.ActorReminder,
                        Convert.ToInt64(reader.GetValue(1))));
                }
            }
        }
        finally
        {
            await conn.CloseAsync();
        }

        return counts;
    }

    /// <summary>
    /// GH-6881. How long the migration's DDL waits for another session's open transaction on a table it alters. Oracle's
    /// own default is not to wait at all: an ALTER TABLE or CREATE INDEX on a table that another session is writing to
    /// fails at once with ORA-00054. PostgreSQL, SQL Server and MySQL wait for the lock instead.
    /// </summary>
    internal static readonly TimeSpan MigrationDdlLockTimeout = TimeSpan.FromSeconds(60);

    public async Task MigrateAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        // GH-6881. A 7.0 node migrates the store on startup while the 6.x nodes of a rolling upgrade, or any other
        // node, keep writing to the inbox. Wait for their transactions rather than failing the startup with ORA-00054
        await setDdlLockTimeoutAsync(conn, MigrationDdlLockTimeout);
        try
        {
            await migrateObjectsAsync(conn);
        }
        finally
        {
            // The session goes back to the pool: put Oracle's default back
            await setDdlLockTimeoutAsync(conn, TimeSpan.Zero);
        }

        await conn.CloseAsync();
    }

    private static async Task setDdlLockTimeoutAsync(OracleConnection conn, TimeSpan timeout)
    {
        await using var cmd = conn.CreateCommand(
            $"ALTER SESSION SET DDL_LOCK_TIMEOUT = {(int)timeout.TotalSeconds}");
        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private async Task migrateObjectsAsync(OracleConnection conn)
    {
        // GH-6137: never drop what the store's objects do not declare
        var objects = AddOnlyStoreSchema.AddOnly(AllObjects());
        foreach (var obj in objects)
        {
            // The Oracle builder, not the default one: ODP.NET will not execute several statements
            // from one command, and Oracle's Table registers six introspection queries as of Weasel
            // 9.25 (weasel#474). DbCommandBuilder.StartNewCommand is a no-op, so the default builder
            // runs them together and Oracle rejects the batch with ORA-03048.
            var builder = new OracleMigrator().CreateCommandBuilder(conn);
            var migration = await SchemaMigration.DetermineAsync(conn, builder, _cancellation, obj);
            if (migration.Difference != SchemaPatchDifference.None)
            {
                try
                {
                    await new OracleMigrator().ApplyAllAsync(conn, migration, AutoCreate.CreateOrUpdate, ct: _cancellation);
                }
                catch (OracleException e) when (e.Number is 955 or 2275 or 1408)
                {
                    // ORA-00955: name already used by existing object
                    // ORA-02275: referential constraint already exists
                    // ORA-01408: such column list already indexed
                }
            }
        }
    }

    public async Task<IReadOnlyList<Envelope>> AllIncomingAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"SELECT {DatabaseConstants.IncomingFields} FROM {SchemaName}.{DatabaseConstants.IncomingTable}");

        var list = await cmd.FetchListAsync(
            OracleEnvelopeReader.IncomingPageReader(), _cancellation);
        await conn.CloseAsync();
        return list;
    }

    public async Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);
        await using var cmd = conn.CreateCommand(
            $"SELECT {DatabaseConstants.OutgoingFields} FROM {SchemaName}.{DatabaseConstants.OutgoingTable}");

        var list = await cmd.FetchListAsync(
            r => OracleEnvelopeReader.ReadOutgoingAsync(r), _cancellation);
        await conn.CloseAsync();
        return list;
    }

    public async Task ReleaseAllOwnershipAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        await using var inCmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.OwnerId} = 0");
        await inCmd.ExecuteNonQueryAsync(_cancellation);

        await using var outCmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.OutgoingTable} SET {DatabaseConstants.OwnerId} = 0");
        await outCmd.ExecuteNonQueryAsync(_cancellation);

        await conn.CloseAsync();
    }

    public async Task ReleaseAllOwnershipAsync(int ownerId)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        // GH-4739: `owner_id <> 0` for parity with MessageDatabase.ReleaseAllOwnershipAsync(int).
        await using var inCmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.IncomingTable} SET {DatabaseConstants.OwnerId} = 0 WHERE {DatabaseConstants.OwnerId} = :ownerId AND {DatabaseConstants.OwnerId} <> 0");
        inCmd.With("ownerId", ownerId);
        await inCmd.ExecuteNonQueryAsync(_cancellation);

        await using var outCmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.OutgoingTable} SET {DatabaseConstants.OwnerId} = 0 WHERE {DatabaseConstants.OwnerId} = :ownerId AND {DatabaseConstants.OwnerId} <> 0");
        outCmd.With("ownerId", ownerId);
        await outCmd.ExecuteNonQueryAsync(_cancellation);

        await conn.CloseAsync();
    }

    // GH-6863. The outgoing half of ReleaseAllOwnershipAsync(int), for a node that was ejected while it was still alive
    async Task IReleaseOutgoingOwnership.ReleaseOutgoingOwnershipAsync(int ownerId)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(_cancellation);

        await using var outCmd = conn.CreateCommand(
            $"UPDATE {SchemaName}.{DatabaseConstants.OutgoingTable} SET {DatabaseConstants.OwnerId} = 0 WHERE {DatabaseConstants.OwnerId} = :ownerId AND {DatabaseConstants.OwnerId} <> 0");
        outCmd.With("ownerId", ownerId);
        await outCmd.ExecuteNonQueryAsync(_cancellation);

        await conn.CloseAsync();
    }

    /// <summary>
    /// GH-6964. Oracle's version of the cheap table probe in <c>MessageDatabase.AssertStorageProvisionedAsync</c>
    /// (GH-4166). Before this Oracle had the no-op default, so a Solo node with the durability agent off read a database
    /// without the schema as provisioned and failed startup on the node table, and AutoCreate.None checked nothing.
    /// </summary>
    public async Task AssertStorageProvisionedAsync(CancellationToken token)
    {
        var tables = new List<string>
        {
            DatabaseConstants.IncomingTable,
            DatabaseConstants.OutgoingTable,
            DatabaseConstants.DeadLetterTable
        };

        if (_settings.Role == MessageStoreRole.Main)
        {
            tables.Add(DatabaseConstants.NodeTableName);
        }

        await using var conn = await _dataSource.OpenConnectionAsync(token);
        try
        {
            foreach (var table in tables)
            {
                var name = $"{SchemaName}.{table}";

                try
                {
                    await using var cmd = conn.CreateCommand($"SELECT 1 FROM {name} WHERE 1 = 0");
                    await cmd.ExecuteNonQueryAsync(token);
                }
                catch (Exception e)
                {
                    throw new InvalidOperationException(
                        $"The Wolverine message storage for database '{Name}' is missing (could not read '{name}'). Run 'resources setup' / IHost.SetupResources(), or enable auto-provisioning with AutoBuildMessageStorageOnStartup.",
                        e);
                }
            }
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    public async Task CheckConnectivityAsync(CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token);
        await using var cmd = conn.CreateCommand("SELECT 1 FROM DUAL");
        await cmd.ExecuteScalarAsync(token);
        await conn.CloseAsync();
    }

    public async Task DeleteAllHandledAsync()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(CancellationToken.None);

        var deleted = 1;

        // Oracle refuses ORDER BY, FETCH FIRST and FOR UPDATE inside an IN subquery (ORA-00907), so this never ran.
        // ROWNUM bounds each batch instead
        var sql = $@"DELETE FROM {SchemaName}.{DatabaseConstants.IncomingTable}
    WHERE status = '{EnvelopeStatus.Handled}' AND ROWNUM <= 10000";

        try
        {
            while (deleted > 0)
            {
                await using var cmd = conn.CreateCommand(sql);
                deleted = await cmd.ExecuteNonQueryAsync();
                await Task.Delay(10.Milliseconds());
            }
        }
        finally
        {
            await conn.CloseAsync();
        }
    }
}
