using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Xunit;

namespace SqliteTests;

/// <summary>
/// GH-6166. Under <see cref="MessageIdentity.IdAndDestination" /> the SQLite dead letter table was keyed by the id
/// alone, so the second destination's dead letter of one envelope id was refused as a duplicate, read as "already
/// dead lettered", and lost with its inbox row. Its key is now <c>(id, received_at)</c>, as the inbox's is here and
/// the dead letter table's is on every other relational store. The shared compliance tests cover the behaviour;
/// these pin the key, and that a table created by an earlier version migrates with its rows, which needs GH-6167
/// </summary>
[Collection("sqlite")]
public class dead_letter_key_under_id_and_destination_6166 : IAsyncLifetime
{
    private SqliteTestDatabase _database = null!;
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        _database = Servers.CreateDatabase(nameof(dead_letter_key_under_id_and_destination_6166));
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

    private async Task<List<string>> deadLetterKeyAsync()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({DatabaseConstants.DeadLetterTable});";

        var key = new List<(int Position, string Column)>();
        await using var reader = await pragma.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var position = reader.GetInt32(5);
            if (position > 0) key.Add((position, reader.GetString(1)));
        }

        return key.OrderBy(x => x.Position).Select(x => x.Column).ToList();
    }

    [Fact]
    public async Task id_only_keys_dead_letters_by_id()
    {
        await startAsync(MessageIdentity.IdOnly);

        (await deadLetterKeyAsync()).ShouldBe(["id"]);
    }

    [Fact]
    public async Task id_and_destination_keys_dead_letters_by_id_and_destination()
    {
        await startAsync(MessageIdentity.IdAndDestination);

        (await deadLetterKeyAsync()).ShouldBe(["id", "received_at"]);
    }

    // Rewrites the dead letter table into the shape every earlier version created under IdAndDestination: keyed by
    // the id alone, with the inbox keyed by (id, received_at)
    private async Task rebuildDeadLettersKeyedByIdAloneAsync()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        string ddl;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "select sql from sqlite_master where type = 'table' and name = $name";
            read.Parameters.AddWithValue("$name", DatabaseConstants.DeadLetterTable);
            ddl = (string)(await read.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }

        var keyedByIdAlone = System.Text.RegularExpressions.Regex.Replace(ddl,
            @"PRIMARY KEY\s*\(\s*id\s*,\s*received_at\s*\)", "PRIMARY KEY (id)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        keyedByIdAlone.ShouldNotBe(ddl, "precondition: the new table is keyed by (id, received_at)");

        // Keeping the rows already in it
        var table = DatabaseConstants.DeadLetterTable;
        await using var rebuild = connection.CreateCommand();
        rebuild.CommandText =
            $"alter table {table} rename to {table}_before; {keyedByIdAlone}; " +
            $"insert into {table} select * from {table}_before; drop table {table}_before;";
        await rebuild.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_id_and_destination_dead_letter_table_keyed_by_id_alone_migrates_with_its_rows()
    {
        // A dead letter written before the upgrade
        var host = await startAsync(MessageIdentity.IdAndDestination);
        var existing = ObjectMother.Envelope();
        await host.GetRuntime().Storage.Inbox.StoreIncomingAsync(existing);
        await host.GetRuntime().Storage.Inbox.MoveToDeadLetterStorageAsync(existing, new DivideByZeroException("old"));
        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();
        _host = null;

        // ...in the table an earlier version created
        await rebuildDeadLettersKeyedByIdAloneAsync();
        (await deadLetterKeyAsync()).ShouldBe(["id"]);

        host = await startAsync(MessageIdentity.IdAndDestination);

        (await deadLetterKeyAsync()).ShouldBe(["id", "received_at"]);

        var store = host.GetRuntime().Storage;
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(existing.Id)).ShouldNotBeNull()
            .ExceptionMessage.ShouldBe("old");

        // And the same id dead lettered at another destination is kept beside it
        var elsewhere = ObjectMother.Envelope();
        elsewhere.Id = existing.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");
        await store.Inbox.StoreIncomingAsync(elsewhere);
        await store.Inbox.MoveToDeadLetterStorageAsync(elsewhere, new DivideByZeroException("new"));

        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([existing.Id]),
                TestContext.Current.CancellationToken))
            .Envelopes.Select(x => x.ExceptionMessage).OrderBy(x => x).ShouldBe(["new", "old"]);
    }
}
