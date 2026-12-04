using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Sqlite;

namespace SqliteTests;

/// <summary>
/// GH-6149. Outside a transaction SQLite commits each statement of a multi-statement command on its own, so a
/// dead-letter insert that failed after the inbox delete lost the message
/// </summary>
[Collection("sqlite")]
public class dead_letter_move_is_atomic_6149 : DeadLetterMoveAtomicityCompliance, IAsyncLifetime
{
    private const string Trigger = "tr_refuse_dead_letters_6149";

    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(dead_letter_move_is_atomic_6149));

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;
            })
            .StartAsync();
    }

    protected override Task refuseDeadLetterWritesAsync()
    {
        return executeAsync(
            $"CREATE TRIGGER {Trigger} BEFORE INSERT ON wolverine_dead_letters " +
            "BEGIN SELECT RAISE(ABORT, 'dead-letter insert refused'); END;");
    }

    protected override Task allowDeadLetterWritesAsync()
    {
        return executeAsync($"DROP TRIGGER IF EXISTS {Trigger};");
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await base.DisposeAsync();
        _database.Dispose();
    }

    private async Task executeAsync(string sql)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }
}
