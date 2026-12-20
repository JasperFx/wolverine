using IntegrationTests;
using Npgsql;
using NSubstitute;
using Shouldly;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace PostgresqlTests.Bugs;

/// <summary>
/// A failed message is cleared after its handler has disposed its own transaction and connection, and clearing rolls
/// the enlisted transaction back. Npgsql reuses one transaction object per pooled physical connection, so that late
/// rollback undid the work of whichever handler had rented the connection in the meantime.
/// </summary>
public class a_late_rollback_leaves_the_next_renters_transaction_alone
{
    [Fact]
    public async Task clearing_a_failed_message_does_not_undo_the_work_of_another_one()
    {
        var token = TestContext.Current.CancellationToken;

        // One physical connection, so the second handler is certain to get the one the first released
        var builder = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            MaxPoolSize = 1,
            ApplicationName = "late_" + Guid.NewGuid().ToString("N")[..8]
        };
        await using var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);

        var context = new MessageContext(Substitute.For<IWolverineRuntime>());

        // The first handler fails: its transaction and connection are disposed on the way out
        var first = await dataSource.OpenConnectionAsync(token);
        var firstTx = await first.BeginTransactionAsync(token);
        await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(Substitute.For<IMessageDatabase>(), firstTx));
        await firstTx.DisposeAsync();
        await first.DisposeAsync();

        // The second handler is part way through its own transaction
        await using var second = await dataSource.OpenConnectionAsync(token);
        await using var secondTx = await second.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("create temp table kept (id int)", second, secondTx);
        await command.ExecuteNonQueryAsync(token);

        await context.ClearAllAsync();

        await Should.NotThrowAsync(() => secondTx.CommitAsync(token));
        command.CommandText = "select to_regclass('pg_temp.kept') is not null";
        command.Transaction = null;
        (await command.ExecuteScalarAsync(token)).ShouldBe(true);
    }

    [Fact]
    public async Task clearing_a_failed_message_still_rolls_back_a_transaction_its_owner_left_open()
    {
        var token = TestContext.Current.CancellationToken;
        await using var dataSource = NpgsqlDataSource.Create(Servers.PostgresConnectionString);
        var context = new MessageContext(Substitute.For<IWolverineRuntime>());

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(Substitute.For<IMessageDatabase>(), tx));
        await using var command = new NpgsqlCommand("create temp table undone (id int)", connection, tx);
        await command.ExecuteNonQueryAsync(token);

        await context.ClearAllAsync();

        command.CommandText = "select to_regclass('pg_temp.undone') is null";
        command.Transaction = null;
        (await command.ExecuteScalarAsync(token)).ShouldBe(true);
    }
}
