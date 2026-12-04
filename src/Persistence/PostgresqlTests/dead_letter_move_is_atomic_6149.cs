using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;

namespace PostgresqlTests;

/// <summary>
/// GH-6149. The dead-letter move runs in an explicit transaction on every relational store now. PostgreSQL was not
/// losing messages before that, and the last test here shows why
/// </summary>
public class dead_letter_move_is_atomic_6149 : DeadLetterMoveAtomicityCompliance
{
    private const string Schema = "dl_atomicity_6149";
    private const string Function = "refuse_dead_letters_6149";
    private const string Trigger = "tr_refuse_dead_letters_6149";

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Durability.Mode = DurabilityMode.Solo;
            })
            .StartAsync();
    }

    protected override async Task refuseDeadLetterWritesAsync()
    {
        await executeAsync(
            $"create or replace function {Schema}.{Function}() returns trigger language plpgsql as " +
            "$$ begin raise exception 'dead-letter insert refused'; end $$;");
        await executeAsync(
            $"create trigger {Trigger} before insert on {Schema}.wolverine_dead_letters " +
            $"for each row execute function {Schema}.{Function}();");
    }

    protected override Task allowDeadLetterWritesAsync()
    {
        return executeAsync($"drop trigger if exists {Trigger} on {Schema}.wolverine_dead_letters;");
    }

    // Npgsql sends every statement of a multi-statement command with one Sync at the end, which PostgreSQL runs as
    // one implicit transaction: the delete went back with the failed insert even without an explicit transaction
    [Fact]
    public async Task npgsql_runs_a_multi_statement_command_as_one_implicit_transaction()
    {
        await executeAsync($"drop table if exists {Schema}.implicit_tx_source; drop table if exists {Schema}.implicit_tx_target;");
        await executeAsync($"create table {Schema}.implicit_tx_source (id int primary key); insert into {Schema}.implicit_tx_source values (1);");
        await executeAsync($"create table {Schema}.implicit_tx_target (id int primary key);");
        await executeAsync(
            $"create or replace function {Schema}.{Function}() returns trigger language plpgsql as " +
            "$$ begin raise exception 'insert refused'; end $$;");
        await executeAsync(
            $"create trigger tr_implicit_tx before insert on {Schema}.implicit_tx_target " +
            $"for each row execute function {Schema}.{Function}();");

        try
        {
            await Should.ThrowAsync<PostgresException>(() => executeAsync(
                $"delete from {Schema}.implicit_tx_source where id = 1; insert into {Schema}.implicit_tx_target values (1);"));

            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var count = new NpgsqlCommand($"select count(*) from {Schema}.implicit_tx_source", conn);
            ((long)(await count.ExecuteScalarAsync(TestContext.Current.CancellationToken))!).ShouldBe(1);
        }
        finally
        {
            await executeAsync($"drop table if exists {Schema}.implicit_tx_source; drop table if exists {Schema}.implicit_tx_target;");
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }
}
