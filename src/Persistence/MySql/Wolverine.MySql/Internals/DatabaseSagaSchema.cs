using Wolverine.Persistence.Sagas;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using MySqlConnector;
using Weasel.Core;
using Weasel.MySql;
using Weasel.MySql.Tables;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;

namespace Wolverine.MySql.Internals;
// GH-4805. "Publinternal": technically public, not part of the supported surface. It is public only
// because generated saga code has to name the closed type to construct it -- a typeof() in generated
// code cannot see an internal type -- and it lives under Internals/ to say so. Do not build an
// application against it.
//
// It used to sit in Wolverine.MySql.Sagas. The Postgresql twin had NO namespace declaration at all, which put a public
// type called DatabaseSagaSchema in the GLOBAL namespace of a shipped package: visible unqualified in
// every file of every consuming project, and colliding by name with the four sibling stores' versions
// of it. All five moved together so the shape is uniform rather than only the broken one fixed.


// AOT note (#2746): Reflection-based STJ over runtime saga state type T.
// Same chunk D / chunk AE / AF / AG pattern: AOT consumers using lightweight
// MySQL saga storage supply a JsonSerializerContext for their saga state types
// or preserve via TrimmerRootDescriptor. T is statically rooted via the
// saga registration (SagaTableDefinition).
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
public class DatabaseSagaSchema<T, TId> : IDatabaseSagaSchema<TId, T> where T : Saga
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
        IdSource = LambdaBuilder.Getter<T, TId>(definition.IdMember);

        _insertSql =
            $"INSERT INTO {settings.SchemaName}.{definition.TableName} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.Version}, last_modified, {SagaTableIndexes.CompletedAtColumn}) VALUES (@id, @body, 1, @last_modified, @completed_at)";
        _updateSql =
            $"UPDATE {settings.SchemaName}.{definition.TableName} SET {DatabaseConstants.Body} = @body, {DatabaseConstants.Version} = @version + 1, last_modified = @last_modified, {SagaTableIndexes.CompletedAtColumn} = @completed_at WHERE {DatabaseConstants.Id} = @id AND {DatabaseConstants.Version} = @version";
        _loadSql =
            $"SELECT body, version, last_modified FROM {settings.SchemaName}.{definition.TableName} WHERE {DatabaseConstants.Id} = @id";

        _deleteSql = $"DELETE FROM {settings.SchemaName}.{definition.TableName} WHERE id = @id";
        _deleteChecksVersion = Wolverine.Actors.ActorTypes.IsActorType(typeof(T));
        if (_deleteChecksVersion) _deleteSql += $" AND {DatabaseConstants.Version} = @version";

        var table = new Table(new DbObjectName(settings.SchemaName!, definition.TableName));
        table.AddColumn<TId>("id").AsPrimaryKey();
        table.AddColumn(DatabaseConstants.Body, "JSON").NotNull();
        table.AddColumn(DatabaseConstants.Version, "INT").DefaultValue(1).NotNull();
        table.AddColumn<DateTimeOffset>("created").DefaultValueByExpression("(UTC_TIMESTAMP(6))").NotNull();
        // GH-5558: DATETIME(6), not the plain DATETIME a DateTimeOffset column maps to, which keeps whole seconds
        // only, so idle saga ranges and their least-recently-modified ordering were accurate to the second
        table.AddColumn("last_modified", "DATETIME(6)").DefaultValueByExpression("(UTC_TIMESTAMP(6))").NotNull();

        // GH-5572: when a retained saga completed, in UTC
        table.AddColumn(SagaTableIndexes.CompletedAtColumn, "DATETIME(6)").AllowNulls();

        // GH-5558: "sagas idle for more than N days" filters on last_modified
        table.Indexes.Add(new IndexDefinition(SagaTableIndexes.LastModifiedIndexName(definition.TableName, 64))
        {
            Columns = [SagaTableIndexes.LastModifiedColumn]
        });

        Table = table;
    }

    public void MarkAsChecked() => HasChecked = true;

    public bool HasChecked { get; private set; }

    public async Task EnsureStorageExistsAsync(CancellationToken cancellationToken)
    {
        if (HasChecked || _settings.AutoCreate == AutoCreate.None) return;

        await using var conn = _settings.DataSource?.CreateConnection() as MySqlConnection ??
                               new MySqlConnection(_settings.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        var migration = await SchemaMigration.DetermineAsync(conn, cancellationToken, Table);

        if (migration.Difference != SchemaPatchDifference.None)
        {
            await new MySqlMigrator().ApplyAllAsync(conn, migration, _settings.AutoCreate, ct: cancellationToken);
        }

        HasChecked = true;
    }

    public ISchemaObject Table { get; }

    public Func<T, TId> IdSource { get; }

    public async Task InsertAsync(T saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        saga.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        var id = IdSource(saga);
        if (id == null || id.Equals(default(TId)))
            throw new LightweightSagaStorageException(nameof(saga));

        await EnsureStorageExistsAsync(cancellationToken);

        var cmd = (MySqlCommand)transaction.Connection!.CreateCommand();
        cmd.Transaction = (MySqlTransaction)transaction;
        cmd.CommandText = _insertSql;
        cmd.Parameters.AddWithValue("@id", id);
        // MySQL JSON columns require string input, not binary
        cmd.Parameters.AddWithValue("@body", JsonSerializer.Serialize(saga, _settings.SagaSerializerOptions));
        cmd.Parameters.AddWithValue("@last_modified", saga.LastModified.UtcDateTime);
        cmd.Parameters.AddWithValue("@completed_at", (object?)saga.CompletedAt?.UtcDateTime ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        saga.Version = 1;
    }

    public async Task UpdateAsync(T saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        saga.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        await EnsureStorageExistsAsync(cancellationToken);

        var id = IdSource(saga);

        var cmd = (MySqlCommand)transaction.Connection!.CreateCommand();
        cmd.Transaction = (MySqlTransaction)transaction;
        cmd.CommandText = _updateSql;
        // MySQL JSON columns require string input, not binary
        cmd.Parameters.AddWithValue("@body", JsonSerializer.Serialize(saga, _settings.SagaSerializerOptions));
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@version", saga.Version);
        cmd.Parameters.AddWithValue("@last_modified", saga.LastModified.UtcDateTime);
        cmd.Parameters.AddWithValue("@completed_at", (object?)saga.CompletedAt?.UtcDateTime ?? DBNull.Value);
        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);

        if (count == 0)
            throw new SagaConcurrencyException(
                $"Saga of type {saga.GetType().FullNameInCode()} and id {id} cannot be updated because of optimistic concurrency violations");

        saga.Version++;
    }

    public async Task DeleteAsync(T saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await EnsureStorageExistsAsync(cancellationToken);

        var cmd = (MySqlCommand)transaction.Connection!.CreateCommand();
        cmd.Transaction = (MySqlTransaction)transaction;
        cmd.CommandText = _deleteSql;
        var id = IdSource(saga);
        cmd.Parameters.AddWithValue("@id", id);
        if (_deleteChecksVersion) cmd.Parameters.AddWithValue("@version", saga.Version);

        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (_deleteChecksVersion && count == 0)
            throw new SagaConcurrencyException(
                $"Actor of type {saga.GetType().FullNameInCode()} and id {id} cannot be completed because it was changed or completed since this copy of it was loaded");
    }

    public async Task<T?> LoadAsync(TId id, DbTransaction tx, CancellationToken cancellationToken)
    {
        await EnsureStorageExistsAsync(cancellationToken);

        var cmd = (MySqlCommand)tx.Connection!.CreateCommand();
        cmd.Transaction = (MySqlTransaction)tx;
        cmd.CommandText = _loadSql;
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        // MySQL JSON columns return string data
        var body = await reader.GetFieldValueAsync<string>(0, cancellationToken);
        var saga = JsonSerializer.Deserialize<T>(body, _settings.SagaSerializerOptions);
        saga!.Version = await reader.GetFieldValueAsync<int>(1, cancellationToken);
        // GH-5345: the column (UTC, no offset) is written with the same value as the property, and it was
        // already maintained before 7.0, so reading it back also backfills sagas whose stored body predates it
        var lastModified = reader.GetDateTime(2);
        saga.LastModified = new DateTimeOffset(DateTime.SpecifyKind(lastModified, DateTimeKind.Utc));

        await reader.CloseAsync();

        return saga;
    }
}
