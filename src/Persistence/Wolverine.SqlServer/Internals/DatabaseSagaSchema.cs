using Wolverine.Persistence.Sagas;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using Microsoft.Data.SqlClient;
using Weasel.Core;
using Weasel.SqlServer;
using Weasel.SqlServer.Tables;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.SqlServer.Util;

namespace Wolverine.SqlServer.Internals;
// GH-4805. "Publinternal": technically public, not part of the supported surface. It is public only
// because generated saga code has to name the closed type to construct it -- a typeof() in generated
// code cannot see an internal type -- and it lives under Internals/ to say so. Do not build an
// application against it.
//
// It used to sit in Wolverine.SqlServer.Sagas. The Postgresql twin had NO namespace declaration at all, which put a public
// type called DatabaseSagaSchema in the GLOBAL namespace of a shipped package: visible unqualified in
// every file of every consuming project, and colliding by name with the four sibling stores' versions
// of it. All five moved together so the shape is uniform rather than only the broken one fixed.


// AOT note (#2746): Reflection-based STJ over runtime saga state type TSaga.
// Same chunk D / chunk AE (Postgresql) pattern: AOT consumers using lightweight
// SQL Server saga storage supply a JsonSerializerContext for their saga state
// types or preserve via TrimmerRootDescriptor. TSaga is statically rooted via
// the saga registration (SagaTableDefinition).
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
public class DatabaseSagaSchema<TId, TSaga> : IDatabaseSagaSchema<TId, TSaga>, IBatchedSagaSchema<TSaga> where TSaga : Saga
{
    private readonly DatabaseSettings _settings;
    private readonly string _insertSql;
    private readonly string _updateSql;
    private readonly string _deleteSql;
    private readonly string _loadSql;

    // GH-7110. An actor kept in memory can have been changed by another node since. Completing it from such a copy is
    // refused, like an update from one. Any other saga was loaded by the message that completes it
    private readonly bool _deleteChecksVersion;

    public DatabaseSagaSchema(SagaTableDefinition definition, DatabaseSettings settings)
    {
        _settings = settings;
        IdSource = LambdaBuilder.Getter<TSaga, TId>(definition.IdMember);

        _insertSql = $"insert into {settings.SchemaName}.{definition.TableName} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.Version}, last_modified, {SagaTableIndexes.CompletedAtColumn}) values (@id, @body, 1, @last_modified, @completed_at)";
        _updateSql =
            $"update {settings.SchemaName}.{definition.TableName} set {DatabaseConstants.Body} = @body, {DatabaseConstants.Version} = @version + 1, last_modified = @last_modified, {SagaTableIndexes.CompletedAtColumn} = @completed_at where {DatabaseConstants.Id} = @id and {DatabaseConstants.Version} = @version";
        _loadSql = $"select body, version, last_modified from {settings.SchemaName}.{definition.TableName} where {DatabaseConstants.Id} = @id";

        _deleteSql = $"delete from {settings.SchemaName}.{definition.TableName} where id = @id";
        _deleteChecksVersion = Wolverine.Actors.ActorTypes.IsActorType(typeof(TSaga));
        if (_deleteChecksVersion) _deleteSql += $" and {DatabaseConstants.Version} = @version";
        
        var table = new Table(new DbObjectName(settings.SchemaName!, definition.TableName));
        if (typeof(TId) == typeof(string) && definition.UseNVarCharForStringId)
        {
            table.AddColumn("id", "nvarchar(100)").AsPrimaryKey();
        }
        else
        {
            table.AddColumn<TId>("id").AsPrimaryKey();
        }

        table.AddColumn(DatabaseConstants.Body, "varbinary(max)").NotNull();
        table.AddColumn(DatabaseConstants.Version, "int").DefaultValue(1).NotNull();
        table.AddColumn<DateTimeOffset>("created").DefaultValueByExpression("SYSDATETIMEOFFSET()").NotNull();
        table.AddColumn<DateTimeOffset>("last_modified").DefaultValueByExpression("SYSDATETIMEOFFSET()").NotNull();

        // GH-5572: when a retained saga completed
        table.AddColumn<DateTimeOffset>(SagaTableIndexes.CompletedAtColumn).AllowNulls();

        // GH-5558: "sagas idle for more than N days" filters on last_modified
        table.Indexes.Add(new IndexDefinition(SagaTableIndexes.LastModifiedIndexName(definition.TableName, 128))
        {
            Columns = [SagaTableIndexes.LastModifiedColumn]
        });

        Table = table;
    }

    public void MarkAsChecked() => HasChecked = true;

    public bool HasChecked { get; private set; }
    
    private async Task ensureStorageExistsAsync(CancellationToken cancellationToken)
    {
        if (HasChecked || _settings.AutoCreate == AutoCreate.None) return;

        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        var migration = await SchemaMigration.DetermineAsync(conn, cancellationToken, Table);

        if (migration.Difference != SchemaPatchDifference.None)
        {
            await new ConnectionConfiguringSqlServerMigrator(_settings.ConfigureConnection).ApplyAllAsync(conn, migration, _settings.AutoCreate, ct: cancellationToken);
        }

        HasChecked = true;
    }

    public ISchemaObject Table { get; }

    public Func<TSaga,TId> IdSource { get; }

    public async Task InsertAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var write = await BuildInsertAsync(saga, transaction, cancellationToken);
        await SagaWriteBatch.ExecuteOneAtATimeAsync(transaction, [write], cancellationToken);
    }

    public async Task UpdateAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var write = await BuildUpdateAsync(saga, transaction, cancellationToken);
        await SagaWriteBatch.ExecuteOneAtATimeAsync(transaction, [write], cancellationToken);
    }

    public async Task DeleteAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var write = await BuildDeleteAsync(saga, transaction, cancellationToken);
        await SagaWriteBatch.ExecuteOneAtATimeAsync(transaction, [write], cancellationToken);
    }

    // GH-7115. Built here, sent by the caller: alone, or in one batch with the inbox "handled" mark

    async ValueTask<BatchedWrite> IBatchedSagaSchema<TSaga>.BuildInsertAsync(TSaga saga, DbTransaction transaction,
        CancellationToken cancellationToken) => await BuildInsertAsync(saga, transaction, cancellationToken);

    async ValueTask<BatchedWrite> IBatchedSagaSchema<TSaga>.BuildUpdateAsync(TSaga saga, DbTransaction transaction,
        CancellationToken cancellationToken) => await BuildUpdateAsync(saga, transaction, cancellationToken);

    async ValueTask<BatchedWrite> IBatchedSagaSchema<TSaga>.BuildDeleteAsync(TSaga saga, DbTransaction transaction,
        CancellationToken cancellationToken) => await BuildDeleteAsync(saga, transaction, cancellationToken);

    internal async ValueTask<BatchedWrite> BuildInsertAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        saga.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        var id = IdSource(saga);
        if (id == null || id.Equals(default(TId))) throw new LightweightSagaStorageException(nameof(saga));
        
        await ensureStorageExistsAsync(cancellationToken);
        var cmd = transaction.CreateCommand(_insertSql)
            .With("id", id!)
            .With("body", JsonSerializer.SerializeToUtf8Bytes(saga, _settings.SagaSerializerOptions))
            .With("last_modified", saga.LastModified)
            .With("completed_at", (object?)saga.CompletedAt ?? DBNull.Value);

        return new BatchedWrite(cmd, (_, _) =>
        {
            saga.Version = 1;
            return Task.CompletedTask;
        });
    }

    internal async ValueTask<BatchedWrite> BuildUpdateAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        saga.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        await ensureStorageExistsAsync(cancellationToken);

        var id = IdSource(saga);
        var cmd = transaction.CreateCommand(_updateSql)
            .With("id", id!)
            .With("body", JsonSerializer.SerializeToUtf8Bytes(saga, _settings.SagaSerializerOptions))
            .With("version", saga.Version)
            .With("last_modified", saga.LastModified)
            .With("completed_at", (object?)saga.CompletedAt ?? DBNull.Value);

        return new BatchedWrite(cmd, (count, _) =>
        {
            if (count == 0)
                throw new SagaConcurrencyException(
                    $"Saga of type {saga.GetType().FullNameInCode()} and id {id} cannot be updated because of optimistic concurrency violations");

            saga.Version++;
            return Task.CompletedTask;
        });
    }

    internal async ValueTask<BatchedWrite> BuildDeleteAsync(TSaga saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await ensureStorageExistsAsync(cancellationToken);
        var id = IdSource(saga);
        var cmd = transaction.CreateCommand(_deleteSql).With("id", id!);
        if (_deleteChecksVersion) cmd.With("version", saga.Version);

        return new BatchedWrite(cmd, (count, _) =>
        {
            if (_deleteChecksVersion && count == 0)
                throw new SagaConcurrencyException(
                    $"Actor of type {saga.GetType().FullNameInCode()} and id {id} cannot be completed because it was changed or completed since this copy of it was loaded");

            return Task.CompletedTask;
        });
    }

    public async Task<TSaga?> LoadAsync(TId id, DbTransaction tx, CancellationToken cancellationToken)
    {
        await ensureStorageExistsAsync(cancellationToken);
        await using var reader = await tx.CreateCommand(_loadSql)
            .With("id", id!)
            .ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var body = await reader.GetFieldValueAsync<byte[]>(0, cancellationToken);
        var saga = JsonSerializer.Deserialize<TSaga>(body, _settings.SagaSerializerOptions);
        saga!.Version = await reader.GetFieldValueAsync<int>(1, cancellationToken);
        // GH-5345: the column is written with the same value as the property, and it was already maintained
        // before 7.0, so reading it back also backfills sagas whose stored body predates the property
        saga.LastModified = await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken);

        await reader.CloseAsync();

        return saga;

    }
}