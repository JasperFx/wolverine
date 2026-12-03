using IntegrationTests;
using JasperFx;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.MySql;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Xunit;

namespace MySqlTests;

/// <summary>
/// GH-6137: the message store's migrations ran under CreateOrUpdate, which drops the columns and indexes a table model
/// does not declare. A node on an older Wolverine version therefore stripped what a newer version had added to the
/// store, on its startup migration or its "resources setup", while nodes on the newer version still depended on it.
/// The store's tables are add-only now: what the running version does not declare is left alone.
/// </summary>
[Collection("mysql")]
public class Bug_6137_message_store_migrations_are_add_only : IAsyncLifetime
{
    private const string SchemaName = "add_only_store_6137";
    private MySqlMessageStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        await executeAsync($"DROP DATABASE IF EXISTS `{SchemaName}`");

        var dataSource = MySqlDataSourceFactory.Create(Servers.MySqlConnectionString);
        var settings = new DatabaseSettings
        {
            ConnectionString = Servers.MySqlConnectionString,
            SchemaName = SchemaName,
            Role = MessageStoreRole.Main
        };

        _store = new MySqlMessageStore(settings, new DurabilitySettings(), dataSource,
            NullLogger<MySqlMessageStore>.Instance, Array.Empty<SagaTableDefinition>());

        await _store.Admin.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<object?> scalarAsync(string sql)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<bool> columnExistsAsync(string table, string column)
    {
        var count = await scalarAsync(
            $"SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = '{SchemaName}' " +
            $"AND table_name = '{table}' AND column_name = '{column}'");
        return Convert.ToInt64(count) == 1;
    }

    private static async Task<bool> indexExistsAsync(string table, string index)
    {
        var count = await scalarAsync(
            $"SELECT COUNT(DISTINCT index_name) FROM information_schema.statistics WHERE table_schema = '{SchemaName}' " +
            $"AND table_name = '{table}' AND index_name = '{index}'");
        return Convert.ToInt64(count) == 1;
    }

    // What a later Wolverine version might add: a nullable column holding data, with its own index, and an index
    // over existing columns of another table
    private static async Task addWhatANewerVersionAddsAsync()
    {
        await executeAsync(
            $"ALTER TABLE `{SchemaName}`.{DatabaseConstants.NodeRecordTableName} ADD COLUMN added_later varchar(50) NULL");
        await executeAsync(
            $"CREATE INDEX idx_added_later ON `{SchemaName}`.{DatabaseConstants.NodeRecordTableName} (added_later)");
        await executeAsync(
            $"CREATE INDEX idx_added_later_received_at ON `{SchemaName}`.{DatabaseConstants.IncomingTable} ({DatabaseConstants.ReceivedAt})");
        await executeAsync(
            $"INSERT INTO `{SchemaName}`.{DatabaseConstants.NodeRecordTableName} (node_number, event_name, description, added_later) " +
            "VALUES (1, 'NodeStarted', 'Sample', 'written by a newer version')");
    }

    private static async Task theAdditionsAreStillThereAsync()
    {
        (await columnExistsAsync(DatabaseConstants.NodeRecordTableName, "added_later")).ShouldBeTrue();
        (await indexExistsAsync(DatabaseConstants.NodeRecordTableName, "idx_added_later")).ShouldBeTrue();
        (await indexExistsAsync(DatabaseConstants.IncomingTable, "idx_added_later_received_at")).ShouldBeTrue();

        var value = await scalarAsync(
            $"SELECT added_later FROM `{SchemaName}`.{DatabaseConstants.NodeRecordTableName} WHERE description = 'Sample'");
        value.ShouldBe("written by a newer version");
    }

    [Fact]
    public void every_table_of_the_store_is_add_only()
    {
        var tables = _store.Objects.OfType<ITable>().ToArray();

        tables.ShouldNotBeEmpty();
        tables.ShouldAllBe(x => x.AddOnlyMigrations);
    }

    [Fact]
    public async Task a_migration_keeps_the_columns_and_indexes_a_newer_version_added()
    {
        await addWhatANewerVersionAddsAsync();

        await _store.Admin.MigrateAsync();

        await theAdditionsAreStillThereAsync();
    }

    [Fact]
    public async Task resource_setup_keeps_the_columns_and_indexes_a_newer_version_added()
    {
        await addWhatANewerVersionAddsAsync();

        // What MessageStoreResource.Setup ("resources setup", AddResourceSetupOnStartup) runs
        await _store.Admin.MigrateAsync(AutoCreate.CreateOrUpdate);

        await theAdditionsAreStillThereAsync();
    }

    [Fact]
    public async Task what_the_store_declares_is_still_migrated()
    {
        // A missing index the model declares comes back, as before
        await executeAsync(
            $"DROP INDEX idx_{DatabaseConstants.NodeRecordTableName}_timestamp ON `{SchemaName}`.{DatabaseConstants.NodeRecordTableName}");
        (await indexExistsAsync(DatabaseConstants.NodeRecordTableName, $"idx_{DatabaseConstants.NodeRecordTableName}_timestamp"))
            .ShouldBeFalse();

        await _store.Admin.MigrateAsync();

        (await indexExistsAsync(DatabaseConstants.NodeRecordTableName, $"idx_{DatabaseConstants.NodeRecordTableName}_timestamp"))
            .ShouldBeTrue();
    }
}
