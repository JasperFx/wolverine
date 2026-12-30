using Wolverine.Persistence.Sagas;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using Oracle.ManagedDataAccess.Client;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Oracle;
using Weasel.Oracle.Tables;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;

namespace Wolverine.Oracle.Internals;
// GH-4805. "Publinternal": technically public, not part of the supported surface. It is public only
// because generated saga code has to name the closed type to construct it -- a typeof() in generated
// code cannot see an internal type -- and it lives under Internals/ to say so. Do not build an
// application against it.
//
// It used to sit in Wolverine.Oracle.Sagas. The Postgresql twin had NO namespace declaration at all, which put a public
// type called DatabaseSagaSchema in the GLOBAL namespace of a shipped package: visible unqualified in
// every file of every consuming project, and colliding by name with the four sibling stores' versions
// of it. All five moved together so the shape is uniform rather than only the broken one fixed.


// AOT note (#2746): Reflection-based STJ over runtime saga state type T.
// Same chunk D / chunk AE / AF / AG / AH pattern: AOT consumers using
// lightweight Oracle saga storage supply a JsonSerializerContext for their
// saga state types or preserve via TrimmerRootDescriptor. T is statically
// rooted via the saga registration (SagaTableDefinition).
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
public class OracleSagaSchema<T, TId> : IDatabaseSagaSchema<TId, T> where T : Saga
{
    private readonly DatabaseSettings _settings;
    private readonly string _insertSql;
    private readonly string _updateSql;
    private readonly string _deleteSql;
    private readonly string _loadSql;

    // GH-7110. An actor kept in memory can have been changed by another node since. Completing it from such a copy is
    // refused, like an update from one. Any other saga was loaded by the message that completes it
    private readonly bool _deleteChecksVersion;

    public OracleSagaSchema(SagaTableDefinition definition, DatabaseSettings settings)
    {
        _settings = settings;
        IdSource = LambdaBuilder.Getter<T, TId>(definition.IdMember);

        var schemaName = (settings.SchemaName ?? "WOLVERINE").ToUpperInvariant();
        var tableName = definition.TableName.ToUpperInvariant();

        _insertSql =
            $"INSERT INTO {schemaName}.{tableName} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.Version}, last_modified, {SagaTableIndexes.CompletedAtColumn}) VALUES (:id, :body, 1, :last_modified, :completed_at)";
        _updateSql =
            $"UPDATE {schemaName}.{tableName} SET {DatabaseConstants.Body} = :body, {DatabaseConstants.Version} = :version + 1, last_modified = :last_modified, {SagaTableIndexes.CompletedAtColumn} = :completed_at WHERE {DatabaseConstants.Id} = :id AND {DatabaseConstants.Version} = :version";
        _loadSql =
            $"SELECT body, version FROM {schemaName}.{tableName} WHERE {DatabaseConstants.Id} = :id";

        _deleteSql = $"DELETE FROM {schemaName}.{tableName} WHERE id = :id";
        _deleteChecksVersion = Wolverine.Actors.ActorTypes.IsActorType(typeof(T));
        if (_deleteChecksVersion) _deleteSql += $" AND {DatabaseConstants.Version} = :version";

        var table = new Table(new OracleObjectName(schemaName, tableName));

        // Determine ID column type
        var idType = typeof(TId);
        if (idType == typeof(Guid))
        {
            table.AddColumn<Guid>("id").AsPrimaryKey();
        }
        else if (idType == typeof(int))
        {
            table.AddColumn<int>("id").AsPrimaryKey();
        }
        else if (idType == typeof(long))
        {
            table.AddColumn<long>("id").AsPrimaryKey();
        }
        else if (idType == typeof(string))
        {
            table.AddColumn("id", "VARCHAR2(200)").AsPrimaryKey();
        }
        else
        {
            table.AddColumn<TId>("id").AsPrimaryKey();
        }

        table.AddColumn(DatabaseConstants.Body, "CLOB").NotNull();
        table.AddColumn(DatabaseConstants.Version, "NUMBER(10)").DefaultValue(1).NotNull();
        table.AddColumn<DateTimeOffset>("created").DefaultValueByExpression("SYSTIMESTAMP AT TIME ZONE 'UTC'").NotNull();
        table.AddColumn<DateTimeOffset>("last_modified").DefaultValueByExpression("SYSTIMESTAMP AT TIME ZONE 'UTC'").NotNull();

        // GH-5572: when a retained saga completed
        table.AddColumn<DateTimeOffset>(SagaTableIndexes.CompletedAtColumn).AllowNulls();

        // GH-5558: "sagas idle for more than N days" filters on last_modified
        table.Indexes.Add(new IndexDefinition(SagaTableIndexes.LastModifiedIndexName(tableName, 128))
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

        // GH-6397. From the store's data source when it carries a builder callback
        await using var conn = _settings.DataSource is OracleDataSource dataSource
            ? dataSource.CreateConnection()
            : new OracleConnection(_settings.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        // The Oracle builder, not the default one: ODP.NET will not execute several statements from
        // one command, and Oracle's Table registers six introspection queries as of Weasel 9.25
        // (weasel#474). DbCommandBuilder.StartNewCommand is a no-op, so the default builder runs
        // them together and Oracle rejects the batch with ORA-03048.
        var builder = new OracleMigrator().CreateCommandBuilder(conn);
        var migration = await SchemaMigration.DetermineAsync(conn, builder, cancellationToken, Table);

        if (migration.Difference != SchemaPatchDifference.None)
        {
            await new OracleMigrator().ApplyAllAsync(conn, migration, _settings.AutoCreate, ct: cancellationToken);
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

        await using var cmd = ((OracleConnection)transaction.Connection!).CreateCommand(_insertSql, (OracleTransaction)transaction);
        addIdParameter(cmd, "id", id);
        cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Clob) { Value = JsonSerializer.Serialize(saga, _settings.SagaSerializerOptions) });
        cmd.Parameters.Add(new OracleParameter("completed_at", OracleDbType.TimeStampTZ)
            { Value = (object?)saga.CompletedAt ?? DBNull.Value });
        // GH-6821: the column holds the application's clock, like the other providers, rather than SYSTIMESTAMP
        cmd.Parameters.Add(new OracleParameter("last_modified", OracleDbType.TimeStampTZ) { Value = saga.LastModified });
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        saga.Version = 1;
    }

    public async Task UpdateAsync(T saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        saga.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        await EnsureStorageExistsAsync(cancellationToken);

        var id = IdSource(saga);

        await using var cmd = ((OracleConnection)transaction.Connection!).CreateCommand(_updateSql, (OracleTransaction)transaction);
        cmd.Parameters.Add(new OracleParameter("body", OracleDbType.Clob) { Value = JsonSerializer.Serialize(saga, _settings.SagaSerializerOptions) });
        cmd.Parameters.Add(new OracleParameter("completed_at", OracleDbType.TimeStampTZ)
            { Value = (object?)saga.CompletedAt ?? DBNull.Value });
        // GH-6821: the column holds the application's clock, like the other providers, rather than SYSTIMESTAMP
        cmd.Parameters.Add(new OracleParameter("last_modified", OracleDbType.TimeStampTZ) { Value = saga.LastModified });
        addIdParameter(cmd, "id", id);
        cmd.With("version", saga.Version);
        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);

        if (count == 0)
            throw new SagaConcurrencyException(
                $"Saga of type {saga.GetType().FullNameInCode()} and id {id} cannot be updated because of optimistic concurrency violations");

        saga.Version++;
    }

    public async Task DeleteAsync(T saga, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await EnsureStorageExistsAsync(cancellationToken);

        await using var cmd = ((OracleConnection)transaction.Connection!).CreateCommand(_deleteSql, (OracleTransaction)transaction);
        var id = IdSource(saga);
        addIdParameter(cmd, "id", id);
        if (_deleteChecksVersion) cmd.With("version", saga.Version);

        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (_deleteChecksVersion && count == 0)
            throw new SagaConcurrencyException(
                $"Actor of type {saga.GetType().FullNameInCode()} and id {id} cannot be completed because it was changed or completed since this copy of it was loaded");
    }

    public async Task<T?> LoadAsync(TId id, DbTransaction tx, CancellationToken cancellationToken)
    {
        await EnsureStorageExistsAsync(cancellationToken);

        await using var cmd = ((OracleConnection)tx.Connection!).CreateCommand(_loadSql, (OracleTransaction)tx);
        addIdParameter(cmd, "id", id);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var body = await reader.GetFieldValueAsync<string>(0, cancellationToken);
        var saga = JsonSerializer.Deserialize<T>(body, _settings.SagaSerializerOptions);
        saga!.Version = Convert.ToInt32(reader.GetValue(1));

        await reader.CloseAsync();

        return saga;
    }

    private static void addIdParameter(OracleCommand cmd, string name, object? id)
    {
        if (id is Guid guidValue)
        {
            cmd.Parameters.Add(new OracleParameter(name, OracleDbType.Raw) { Value = guidValue.ToByteArray() });
        }
        else
        {
            cmd.With(name, id!);
        }
    }
}
