using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.MySql;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;

namespace MySqlTests;

/// <summary>
/// GH-6149. With autocommit on, MySQL commits each statement of a multi-statement command on its own, so a
/// dead-letter insert that failed after the inbox delete lost the message
/// </summary>
[Collection("mysql")]
public class dead_letter_move_is_atomic_6149 : DeadLetterMoveAtomicityCompliance
{
    private const string Schema = "dl_atomicity_6149";
    private const string Trigger = "tr_refuse_dead_letters_6149";

    public override async Task<IHost> BuildCleanHost()
    {
        // Create the schema before the host's node agent looks for it
        var dataSource = MySqlDataSourceFactory.Create(Servers.MySqlConnectionString);
        var store = new MySqlMessageStore(
            new DatabaseSettings { SchemaName = Schema, Role = MessageStoreRole.Main },
            new DurabilitySettings(), dataSource, NullLogger<MySqlMessageStore>.Instance);
        await store.Admin.MigrateAsync();
        await store.DisposeAsync();

        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, Schema);
                opts.Durability.Mode = DurabilityMode.Solo;
            })
            .StartAsync();
    }

    protected override Task refuseDeadLetterWritesAsync()
    {
        return executeAsync(
            $"CREATE TRIGGER `{Schema}`.`{Trigger}` BEFORE INSERT ON `{Schema}`.`wolverine_dead_letters` " +
            "FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'dead-letter insert refused'");
    }

    protected override Task allowDeadLetterWritesAsync()
    {
        return executeAsync($"DROP TRIGGER IF EXISTS `{Schema}`.`{Trigger}`");
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }
}
