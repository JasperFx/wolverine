using Microsoft.Data.Sqlite;
using Weasel.Core;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace SqliteTests;

/// <summary>
/// GH-6786. <c>ReleaseOrphanedMessagesCommand</c> releases a dead node's rows with
/// <see cref="IMessageDatabase.BatchedReleaseOwnershipSql" /> and loops until a short batch. SQLite returned null,
/// which means "cannot bound it", so the sweep released everything the node owned in one UPDATE while holding the
/// database's only write lock. The statement is bounded through the same rowid subquery as the reaps.
/// </summary>
public class bounded_release_of_a_dead_nodes_rows_6786 : IAsyncLifetime
{
    private const int DeadNode = 9_006;

    private readonly SqliteTestDatabase _database = Servers.CreateDatabase("bounded_release_6786");
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing else may release the dead node's rows while the statement is counted
                opts.Durability.OrphanedMessageSweepPollingTime = TimeSpan.FromHours(1);
            }).StartAsync();

        await _host.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database.Dispose();
    }

    private IMessageDatabase theDatabase => (IMessageDatabase)_host.GetRuntime().Storage;

    [Fact]
    public async Task one_statement_releases_at_most_the_batch_size_and_only_the_dead_nodes_rows()
    {
        var store = _host.GetRuntime().Storage;

        var dead = Enumerable.Range(0, 5).Select(_ => incoming(DeadNode)).ToList();
        var live = incoming(DeadNode + 1);
        await store.Inbox.StoreIncomingAsync([..dead, live]);

        var sql = theDatabase.BatchedReleaseOwnershipSql(theDatabase.DbObjectNameFor(DatabaseConstants.IncomingTable),
            DeadNode.ToString(), 2);
        sql.ShouldNotBeNull("null makes the sweep release every row of the node in one statement");

        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        (await executeAsync(conn, sql)).ShouldBe(2);
        (await executeAsync(conn, sql)).ShouldBe(2);
        (await executeAsync(conn, sql)).ShouldBe(1);
        (await executeAsync(conn, sql)).ShouldBe(0);

        var rows = await store.Admin.AllIncomingAsync();
        rows.Where(x => dead.Any(d => d.Id == x.Id)).ShouldAllBe(x => x.OwnerId == 0);
        rows.Single(x => x.Id == live.Id).OwnerId.ShouldBe(DeadNode + 1);
    }

    private static Envelope incoming(int owner) => new()
    {
        Id = Guid.NewGuid(),
        Data = [1, 2, 3],
        MessageType = "release-6786",
        ContentType = EnvelopeConstants.JsonContentType,
        Destination = new Uri("local://release-6786"),
        Status = EnvelopeStatus.Incoming,
        OwnerId = owner
    };

    private static async Task<int> executeAsync(SqliteConnection conn, string sql)
    {
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
