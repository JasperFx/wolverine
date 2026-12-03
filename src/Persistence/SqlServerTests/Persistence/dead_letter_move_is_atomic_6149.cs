using IntegrationTests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.SqlServer;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6149. SQL Server committed each statement of the untransacted dead-letter batch on its own, so a dead-letter
/// insert that failed after the inbox delete lost the message. The issue's repro: a trigger that refuses the insert
/// </summary>
public class dead_letter_move_is_atomic_6149 : DeadLetterMoveAtomicityCompliance
{
    private const string Schema = "dl_atomicity_6149";
    private const string Trigger = "tr_refuse_dead_letters_6149";
    private const string Constraint = "ck_refuse_dead_letters_6149";

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
                opts.Durability.Mode = DurabilityMode.Solo;
            })
            .StartAsync();
    }

    // THROW in a trigger aborts the batch, and SQL Server rolls the transaction back before the client can
    protected override Task refuseDeadLetterWritesAsync()
    {
        return executeAsync(
            $"CREATE TRIGGER [{Schema}].[{Trigger}] ON [{Schema}].[wolverine_dead_letters] " +
            "INSTEAD OF INSERT AS BEGIN THROW 50001, 'dead-letter insert refused', 1; END");
    }

    protected override async Task allowDeadLetterWritesAsync()
    {
        await executeAsync($"DROP TRIGGER IF EXISTS [{Schema}].[{Trigger}]");
        await executeAsync(
            $"ALTER TABLE [{Schema}].[wolverine_dead_letters] DROP CONSTRAINT IF EXISTS [{Constraint}]");
    }

    // A constraint violation only ends the statement, the way a missing permission does: the transaction is still
    // open on the server, with the inbox delete in it, until the client rolls it back
    [Fact]
    public async Task a_dead_letter_insert_refused_by_a_statement_level_error_leaves_the_inbox_row()
    {
        var envelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await executeAsync(
            $"ALTER TABLE [{Schema}].[wolverine_dead_letters] WITH NOCHECK ADD CONSTRAINT [{Constraint}] CHECK (1 = 0)");

        var ex = await Should.ThrowAsync<SqlException>(() =>
            thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!")));
        ex.Number.ShouldBe(547);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(1);
        counts.DeadLetter.ShouldBe(0);
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        await conn.CloseAsync();
    }
}
