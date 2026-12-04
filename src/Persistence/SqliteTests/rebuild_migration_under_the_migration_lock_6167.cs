using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Xunit;

namespace SqliteTests;

/// <summary>
/// GH-6167. The SQLite migration lock is an open <c>BEGIN EXCLUSIVE</c> transaction, and a migration SQLite can only
/// apply by rebuilding a table opens its own transaction, which failed inside the lock's with "cannot start a
/// transaction within a transaction". So no such migration could run: switching an existing database from IdOnly to
/// IdAndDestination, which changes the inbox's primary key, failed host startup
/// </summary>
[Collection("sqlite")]
public class rebuild_migration_under_the_migration_lock_6167 : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        _database = Servers.CreateDatabase(nameof(rebuild_migration_under_the_migration_lock_6167));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        _database.Dispose();
    }

    private async Task<IHost> startAsync(MessageIdentity identity)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.MessageIdentity = identity;
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Services.AddResourceSetupOnStartup();
            })
            .StartAsync(TestContext.Current.CancellationToken);

        return _host;
    }

    [Fact]
    public async Task an_existing_database_switched_to_id_and_destination_migrates_its_inbox_with_its_rows()
    {
        var host = await startAsync(MessageIdentity.IdOnly);
        var envelope = ObjectMother.Envelope();
        await host.GetRuntime().Storage.Inbox.StoreIncomingAsync(envelope);
        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();
        _host = null;

        host = await startAsync(MessageIdentity.IdAndDestination);

        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({DatabaseConstants.IncomingTable});";

        var key = new List<(int Position, string Column)>();
        await using (var reader = await pragma.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                var position = reader.GetInt32(5);
                if (position > 0) key.Add((position, reader.GetString(1)));
            }
        }

        key.OrderBy(x => x.Position).Select(x => x.Column).ShouldBe(["id", "received_at"]);

        (await host.GetRuntime().Storage.Admin.AllIncomingAsync()).ShouldContain(x => x.Id == envelope.Id);
    }
}
