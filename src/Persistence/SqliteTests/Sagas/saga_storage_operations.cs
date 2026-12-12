using JasperFx;
using Shouldly;
using Weasel.Sqlite;
using Weasel.Sqlite.Tables;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Sqlite.Internals;

namespace SqliteTests.Sagas;

public class saga_storage_operations : SqliteContext, IAsyncLifetime
{
    private readonly DatabaseSagaSchema<LightweightSaga, Guid> _theSchema;
    private readonly string _connectionString;
    private readonly SqliteDataSource _dataSource;
    private readonly SqliteTestDatabase _database;

    public saga_storage_operations()
    {
        _database = Servers.CreateDatabase(nameof(saga_storage_operations));
        _connectionString = _database.ConnectionString;
        _dataSource = new SqliteDataSource(_connectionString);

        var settings = new DatabaseSettings
        {
            ConnectionString = _connectionString,
            SchemaName = "main",
            DataSource = _dataSource,
        };

        var definition = new SagaTableDefinition(typeof(LightweightSaga), null);
        _theSchema = new DatabaseSagaSchema<LightweightSaga, Guid>(definition, settings);
    }

    public async ValueTask InitializeAsync()
    {
        // Create the saga table before any tests run (avoids locking issues
        // when ensureStorageExistsAsync opens a second connection while a transaction is open)
        await using var conn = await _dataSource.OpenConnectionAsync();
        var table = (Table)_theSchema.Table;
        var sql = table.ToBasicCreateTableSql();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        _theSchema.MarkAsChecked();
    }

    public ValueTask DisposeAsync()
    {
        _dataSource.Dispose();
        _database.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task load_with_no_document_happily_returns_null()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);

        using var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = await _theSchema.LoadAsync(Guid.NewGuid(), tx, CancellationToken.None);
        saga.ShouldBeNull();
    }

    [Fact]
    // GH-6446: the same LightweightSagaStorageException (an ArgumentOutOfRangeException) as the other lightweight stores
    public async Task get_a_lightweight_saga_storage_exception_for_missing_id()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = new LightweightSaga
        {
            Id = Guid.Empty,
            Name = "Xavier Worthy",
        };

        await Should.ThrowAsync<LightweightSagaStorageException>(async () =>
        {
            await _theSchema.InsertAsync(saga, db, CancellationToken.None);
        });
    }

    [Fact]
    public async Task insert_then_load()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = new LightweightSaga
        {
            Id = Guid.NewGuid(),
            Name = "Xavier Worthy",
        };

        await _theSchema.InsertAsync(saga, db, CancellationToken.None);
        await db.CommitAsync(TestContext.Current.CancellationToken);

        using var db2 = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var saga2 = await _theSchema.LoadAsync(saga.Id, db2, CancellationToken.None);

        saga2!.Name.ShouldBe("Xavier Worthy");
    }

    [Fact]
    public async Task insert_update_then_load()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = new LightweightSaga
        {
            Id = Guid.NewGuid(),
            Name = "Xavier Worthy",
        };

        await _theSchema.InsertAsync(saga, db, CancellationToken.None);

        saga.Name = "Hollywood Brown";
        await _theSchema.UpdateAsync(saga, db, CancellationToken.None);
        await db.CommitAsync(TestContext.Current.CancellationToken);

        using var db2 = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var saga2 = await _theSchema.LoadAsync(saga.Id, db2, CancellationToken.None);

        saga2!.Name.ShouldBe("Hollywood Brown");
    }

    [Fact]
    public async Task insert_then_delete()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = new LightweightSaga
        {
            Id = Guid.NewGuid(),
            Name = "Xavier Worthy",
        };

        await _theSchema.InsertAsync(saga, db, CancellationToken.None);

        await _theSchema.DeleteAsync(saga, db, CancellationToken.None);
        await db.CommitAsync(TestContext.Current.CancellationToken);

        using var db2 = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var saga2 = await _theSchema.LoadAsync(saga.Id, db2, CancellationToken.None);
        saga2.ShouldBeNull();
    }

    [Fact]
    public async Task concurrency_exception_when_version_does_not_match()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);

        var db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var saga = new LightweightSaga
        {
            Id = Guid.NewGuid(),
            Name = "Xavier Worthy",
        };

        await _theSchema.InsertAsync(saga, db, CancellationToken.None);
        await db.CommitAsync(TestContext.Current.CancellationToken);
        await db.DisposeAsync();

        db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        saga.Name = "Rashee Rice";
        await _theSchema.UpdateAsync(saga, db, CancellationToken.None);
        await db.CommitAsync(TestContext.Current.CancellationToken);
        await db.DisposeAsync();

        db = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        // I'm rewinding the version to make it throw
        saga.Version = 1;

        // GH-4511: this has to be SagaConcurrencyException rather than a bare Exception so that
        // OnException<ConcurrencyException>() matches on Sqlite exactly as it does on every other
        // lightweight saga provider
        var ex = await Should.ThrowAsync<SagaConcurrencyException>(async () =>
        {
            await _theSchema.UpdateAsync(saga, db, CancellationToken.None);
            await db.CommitAsync();
            await db.DisposeAsync();
        });

        ex.ShouldBeAssignableTo<ConcurrencyException>();
        ex.Message.ShouldContain(typeof(LightweightSaga).FullName!);
        ex.Message.ShouldContain(saga.Id.ToString());
    }
    // GH-5345. The column keeps whatever precision the database has, so values read back are compared to
    // what was written with a small tolerance; ordering is compared strictly between two values read back.
    [Fact]
    public async Task insert_and_update_stamp_last_modified_over_any_user_value()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);

        var backdated = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var saga = new LightweightSaga
        {
            Id = Guid.NewGuid(),
            Name = "Xavier Worthy",
            LastModified = backdated
        };

        var before = DateTimeOffset.UtcNow;
        await using (var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await _theSchema.InsertAsync(saga, tx, CancellationToken.None);
            await tx.CommitAsync(TestContext.Current.CancellationToken);
        }

        saga.LastModified.ShouldBeGreaterThanOrEqualTo(before);

        LightweightSaga inserted;
        await using (var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            inserted = (await _theSchema.LoadAsync(saga.Id, tx, CancellationToken.None))!;
        }

        (inserted.LastModified - saga.LastModified).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(1));

        await Task.Delay(1100, TestContext.Current.CancellationToken);

        inserted.Name = "Hollywood Brown";
        inserted.LastModified = backdated;
        await using (var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await _theSchema.UpdateAsync(inserted, tx, CancellationToken.None);
            await tx.CommitAsync(TestContext.Current.CancellationToken);
        }

        LightweightSaga updated;
        await using (var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            updated = (await _theSchema.LoadAsync(saga.Id, tx, CancellationToken.None))!;
        }

        updated.Name.ShouldBe("Hollywood Brown");
        updated.LastModified.ShouldBeGreaterThan(saga.LastModified);
        (updated.LastModified - inserted.LastModified).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task load_backfills_last_modified_from_the_column_for_a_row_written_before_7_0()
    {
        await using var conn = await _dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);

        // A body with no LastModified at all, as every saga written before 7.0 has
        var id = Guid.NewGuid();
        var body = $"{{\"Id\":\"{id}\",\"Name\":\"Old Saga\"}}";

        var table = new SagaTableDefinition(typeof(LightweightSaga), null).TableName;
        await using (var cmd = (Microsoft.Data.Sqlite.SqliteCommand)conn.CreateCommand())
        {
            cmd.CommandText = $"insert into {table} (id, body, version) values (@id, @body, 1)";
            cmd.Parameters.AddWithValue("@id", id.ToString());
            cmd.Parameters.AddWithValue("@body", body);
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var loaded = await _theSchema.LoadAsync(id, tx, CancellationToken.None);

        loaded!.Name.ShouldBe("Old Saga");
        loaded.LastModified.ShouldNotBe(default);
        (loaded.LastModified - DateTimeOffset.UtcNow).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(5));
    }

}

public class LightweightSaga : Saga
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}
