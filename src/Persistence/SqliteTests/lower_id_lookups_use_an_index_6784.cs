using Microsoft.Data.Sqlite;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace SqliteTests;

/// <summary>
/// GH-6784 and GH-6785. The SQLite store and queue transport find inbox and outbox rows by <c>lower(id)</c>, because
/// ids reach those tables both as Guid parameters (upper case) and as text (lower case). The TEXT primary key cannot
/// serve that comparison, so the outbox delete after every send, the queue sender's moves and the durable pop's inbox
/// probe each scanned the table under SQLite's one write lock. These read the plans SQLite chooses, so they fail the
/// day one of these lookups goes back to a scan.
/// </summary>
public class lower_id_lookups_use_an_index_6784 : IAsyncLifetime
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase("lower_id_6784");
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;
            }).StartAsync();

        await _host.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database.Dispose();
    }

    private string tableFor(string table) => ((IMessageDatabase)_host.GetRuntime().Storage).TableNameFor(table);

    private async Task<string> planFor(string sql)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var command = conn.CreateCommand();
        command.CommandText = $"explain query plan {sql}";
        command.Parameters.AddWithValue("id", Guid.NewGuid().ToString());

        var details = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            details.Add(reader.GetString(3));
        }

        return string.Join(" | ", details);
    }

    [Theory]
    [InlineData(DatabaseConstants.OutgoingTable)]
    [InlineData(DatabaseConstants.IncomingTable)]
    public async Task a_lookup_by_lower_id_uses_the_expression_index(string table)
    {
        var plan = await planFor($"delete from {tableFor(table)} where lower(id) = lower(@id)");

        plan.ShouldContain("_lower_id");
        plan.ShouldNotContain($"SCAN {tableFor(table)}");
    }

    [Fact]
    public async Task an_in_list_of_lower_ids_uses_the_expression_index()
    {
        var table = tableFor(DatabaseConstants.OutgoingTable);
        var plan = await planFor(
            $"delete from {table} where lower(id) in ('{Guid.NewGuid():D}', '{Guid.NewGuid():D}', '{Guid.NewGuid():D}')");

        plan.ShouldContain("_lower_id");
        plan.ShouldNotContain($"SCAN {table}");
    }

    [Fact]
    public async Task recovery_and_cleanup_read_their_partial_indexes()
    {
        var incoming = tableFor(DatabaseConstants.IncomingTable);
        var outgoing = tableFor(DatabaseConstants.OutgoingTable);

        (await planFor($"select id from {incoming} where owner_id = 0 and status = 'Incoming' and received_at = @id limit 100"))
            .ShouldContain("_recover");

        (await planFor($"select id from {incoming} where status = 'Handled' and keep_until <= @id"))
            .ShouldContain("_keep_until");

        (await planFor($"select id from {incoming} where owner_id in (5, 6) and owner_id <> 0"))
            .ShouldContain("_owner");

        (await planFor($"select id from {outgoing} where owner_id = 0 and destination = @id"))
            .ShouldContain("_recover");

        (await planFor($"select id from {outgoing} where owner_id in (5, 6) and owner_id <> 0"))
            .ShouldContain("_owner");
    }
}
