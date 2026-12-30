using System.Globalization;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using Microsoft.Data.Sqlite;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;

namespace Wolverine.Sqlite.Internals;
// GH-4805. "Publinternal": technically public, not part of the supported surface. It is public only
// because generated saga code has to name the closed type to construct it -- a typeof() in generated
// code cannot see an internal type -- and it lives under Internals/ to say so. Do not build an
// application against it.
//
// It used to sit in Wolverine.Sqlite.Sagas. The Postgresql twin had NO namespace declaration at all, which put a public
// type called DatabaseSagaSchema in the GLOBAL namespace of a shipped package: visible unqualified in
// every file of every consuming project, and colliding by name with the four sibling stores' versions
// of it. All five moved together so the shape is uniform rather than only the broken one fixed.


// AOT note (#2746): Reflection-based STJ over runtime saga state type T.
// Same chunk D / chunk AE (Postgresql) / AF (SqlServer) pattern: AOT consumers
// using lightweight Sqlite saga storage supply a JsonSerializerContext for their
// saga state types or preserve via TrimmerRootDescriptor. T is statically rooted
// via the saga registration (SagaTableDefinition).
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "Reflection-based STJ over runtime saga state type; AOT consumers supply a JsonSerializerContext. See AOT guide.")]
public class DatabaseSagaSchema<T, TId> : IDatabaseSagaSchema<TId, T>, ISqliteSagaSchema where T : Saga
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

        var idColumn = typeof(TId) == typeof(Guid) || typeof(TId) == typeof(string) ? "TEXT" : "INTEGER";

        // GH-3943: SQLite has no schemas, so a configured schema name prefixes the saga table just
        // like it prefixes the envelope storage tables. That is what keeps two logically separate
        // Wolverine table sets from colliding inside the one database file.
        var tableName = TablePrefixing.Apply(settings.SchemaName, definition.TableName);

        _insertSql = $"insert into {tableName} ({DatabaseConstants.Id}, {DatabaseConstants.Body}, {DatabaseConstants.Version}, last_modified, {SagaTableIndexes.CompletedAtColumn}) values (@id, @body, 1, @last_modified, @completed_at)";
        _updateSql =
            $"update {tableName} set {DatabaseConstants.Body} = @body, {DatabaseConstants.Version} = @version + 1, last_modified = @last_modified, {SagaTableIndexes.CompletedAtColumn} = @completed_at where {DatabaseConstants.Id} = @id and {DatabaseConstants.Version} = @version";
        _loadSql = $"select body, version, last_modified from {tableName} where {DatabaseConstants.Id} = @id";

        _deleteSql = $"delete from {tableName} where id = @id";
        _deleteChecksVersion = Wolverine.Actors.ActorTypes.IsActorType(typeof(T));
        if (_deleteChecksVersion) _deleteSql += $" and {DatabaseConstants.Version} = @version";

        var table = new Table(new SqliteObjectName(tableName));
        table.AddColumn("id", idColumn).AsPrimaryKey();
        table.AddColumn(DatabaseConstants.Body, "TEXT").NotNull();
        table.AddColumn(DatabaseConstants.Version, "INTEGER").DefaultValue(1).NotNull();
        table.AddColumn("created", "TEXT").NotNull().DefaultValueByExpression("(datetime('now'))");
        table.AddColumn("last_modified", "TEXT").NotNull().DefaultValueByExpression("(datetime('now'))");

        // GH-5572: when a retained saga completed, as sortable UTC text like last_modified
        table.AddColumn(SagaTableIndexes.CompletedAtColumn, "TEXT").AllowNulls();

        // GH-5558: "sagas idle for more than N days" filters on last_modified
        table.Indexes.Add(new IndexDefinition(SagaTableIndexes.LastModifiedIndexName(tableName, 128))
        {
            Columns = [SagaTableIndexes.LastModifiedColumn]
        });

        Table = table;
    }

    public void MarkAsChecked() => HasChecked = true;

    public bool HasChecked { get; private set; }

    bool ISqliteSagaSchema.MayChangeTheTable => !HasChecked && _settings.AutoCreate != AutoCreate.None;

    private async Task ensureStorageExistsAsync(DbTransaction? tx, CancellationToken cancellationToken)
    {
        if (HasChecked || _settings.AutoCreate == AutoCreate.None) return;

        if (tx?.Connection is SqliteConnection)
        {
            var table = (Table)Table;
            var tableExists = await tx.CreateCommand("select count(*) from sqlite_master where type = 'table' and name = @name")
                .With("name", table.Identifier.Name)
                .ExecuteScalarAsync(cancellationToken)
                .ConfigureAwait(false);

            if (Convert.ToInt32(tableExists) == 0)
            {
                var createSql = table.ToBasicCreateTableSql();

                await tx.CreateCommand(createSql)
                    .ExecuteNonQueryAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // GH-5572: a table created before 7.0 has no completed_at column, and the insert and update need it
                var hasCompletedAt = await tx.CreateCommand(
                        $"select count(*) from pragma_table_info(@name) where name = '{SagaTableIndexes.CompletedAtColumn}'")
                    .With("name", table.Identifier.Name)
                    .ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (Convert.ToInt32(hasCompletedAt) == 0)
                {
                    await tx.CreateCommand(
                            $"alter table {table.Identifier.Name} add column {SagaTableIndexes.CompletedAtColumn} TEXT")
                        .ExecuteNonQueryAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            HasChecked = true;
            return;
        }

        SqliteConnection? ownedConnection = null;

        try
        {
            var dataSource = _settings.DataSource;
            if (dataSource == null)
            {
                var connectionString = _settings.ConnectionString
                                       ?? throw new InvalidOperationException("Either DataSource or ConnectionString is required");

                dataSource = _settings.DataSource = new WolverineSqliteDataSource(connectionString);
            }

            ownedConnection = (SqliteConnection)await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var conn = ownedConnection;
            var migration = await SchemaMigration.DetermineAsync(conn, cancellationToken, Table);

            if (migration.Difference != SchemaPatchDifference.None)
            {
                await new SqliteMigrator().ApplyAllAsync(conn, migration, _settings.AutoCreate, ct: cancellationToken);
            }

            HasChecked = true;
        }
        finally
        {
            if (ownedConnection != null)
            {
                await ownedConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public Func<T, TId> IdSource { get; }
    public ISchemaObject Table { get; }

    public async Task InsertAsync(T document, DbTransaction tx, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        document.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        await ensureStorageExistsAsync(tx, cancellationToken);

        var json = JsonSerializer.Serialize(document, _settings.SagaSerializerOptions);
        var id = IdSource(document);

        if (id == null || EqualityComparer<TId>.Default.Equals(id, default!))
        {
            // GH-6446: the same exception as the other lightweight saga stores, linked to its error reference page
            throw new LightweightSagaStorageException("saga");
        }

        await tx.CreateCommand(_insertSql)
            .With("id", id.ToString()!)
            .With("body", json)
            .With("last_modified", formatTimestamp(document.LastModified))
            .With("completed_at", document.CompletedAt.HasValue ? formatTimestamp(document.CompletedAt.Value) : DBNull.Value)
            .ExecuteNonQueryAsync(cancellationToken);

        document.Version = 1;
    }

    public async Task<T?> LoadAsync(TId id, DbTransaction tx, CancellationToken cancellationToken)
    {
        await ensureStorageExistsAsync(tx, cancellationToken);

        await using var cmd = tx.CreateCommand(_loadSql)
            .With("id", id?.ToString() ?? throw new InvalidOperationException("Saga id cannot be null"));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var body = await reader.GetFieldValueAsync<string>(0, cancellationToken);
        var version = await reader.GetFieldValueAsync<long>(1, cancellationToken);
        var lastModified = await reader.GetFieldValueAsync<string>(2, cancellationToken);

        var document = JsonSerializer.Deserialize<T>(body, _settings.SagaSerializerOptions);
        if (document != null)
        {
            document.Version = (int)version;

            // GH-5345: the column is written with the same value as the property, and it was already
            // maintained (by datetime('now')) before 7.0, so reading it back also backfills sagas whose
            // stored body predates the property
            if (DateTimeOffset.TryParse(lastModified, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                document.LastModified = parsed;
            }
        }

        return document;
    }

    public async Task UpdateAsync(T document, DbTransaction tx, CancellationToken cancellationToken)
    {
        // GH-5345: the storage, not user code, owns LastModified. Set before the body is serialized.
        document.LastModified = (_settings.Durability?.Clock ?? TimeProvider.System).GetUtcNow();
        await ensureStorageExistsAsync(tx, cancellationToken);

        var json = JsonSerializer.Serialize(document, _settings.SagaSerializerOptions);
        var id = IdSource(document);

        var count = await tx.CreateCommand(_updateSql)
            .With("id", id?.ToString() ?? throw new InvalidOperationException("Saga id cannot be null"))
            .With("body", json)
            .With("version", document.Version)
            .With("last_modified", formatTimestamp(document.LastModified))
            .With("completed_at", document.CompletedAt.HasValue ? formatTimestamp(document.CompletedAt.Value) : DBNull.Value)
            .ExecuteNonQueryAsync(cancellationToken);

        if (count == 0)
        {
            throw new SagaConcurrencyException(
                $"Saga of type {document.GetType().FullNameInCode()} and id {id} cannot be updated because of optimistic concurrency violations");
        }

        document.Version++;
    }

    // Same shape as SQLite's own datetime('now'), which wrote this column before 7.0, plus milliseconds:
    // values stay sortable as text and comparable with the column's older rows
    internal static string formatTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public async Task DeleteAsync(T document, DbTransaction tx, CancellationToken cancellationToken)
    {
        await ensureStorageExistsAsync(tx, cancellationToken);

        var id = IdSource(document);

        var cmd = tx.CreateCommand(_deleteSql)
            .With("id", id?.ToString() ?? throw new InvalidOperationException("Saga id cannot be null"));
        if (_deleteChecksVersion) cmd.With("version", document.Version);

        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (_deleteChecksVersion && count == 0)
        {
            throw new SagaConcurrencyException(
                $"Actor of type {document.GetType().FullNameInCode()} and id {id} cannot be completed because it was changed or completed since this copy of it was loaded");
        }
    }
}

/// <summary>
/// GH-7117. Whether using a saga's table may first have to create or alter it, which needs the write lock
/// </summary>
internal interface ISqliteSagaSchema
{
    bool MayChangeTheTable { get; }
}
