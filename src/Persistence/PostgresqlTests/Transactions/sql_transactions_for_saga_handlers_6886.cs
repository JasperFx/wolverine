using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Util;

namespace PostgresqlTests.Transactions;

/// <summary>
/// GH-6886. A saga in the lightweight saga tables whose handlers take an NpgsqlConnection and NpgsqlTransaction joins
/// the saga storage's own transaction: the handler's SQL, the saga state, the inbox "handled" mark and the outgoing
/// messages commit together, or not at all
/// </summary>
public class sql_transactions_for_saga_handlers_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_saga_6886";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.AddSagaType<SqlTxOrderSaga>("orders_saga");
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();
                opts.OnException<SqlTxShippingFailure>().MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SqlTxOrderSaga))
                    .IncludeType(typeof(SqlTxOrderStartedHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync($"""
            create table {Schema}.orders (id uuid primary key, amount numeric not null, shipped boolean not null default false);
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger orders after insert or update on {Schema}.orders
                for each row execute function {Schema}.write_down('order');
            create trigger saga after insert or update on {Schema}.orders_saga
                for each row execute function {Schema}.write_down('saga');
            create trigger handled after insert or update on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status = 'Handled' and new.message_type <> '{typeof(SqlTxOrderStarted).ToMessageTypeName()}')
                execute function {Schema}.write_down('handled');
            create trigger sent after insert on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status <> 'Handled' and new.message_type = '{typeof(SqlTxOrderStarted).ToMessageTypeName()}')
                execute function {Schema}.write_down('sent');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_sql_the_saga_state_the_handled_mark_and_the_outgoing_message_commit_in_one_transaction()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new StartSqlTxOrder(id, 25));

        tracked.Executed.SingleMessage<SqlTxOrderStarted>().Id.ShouldBe(id);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "order", "saga", "sent"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task a_saga_handler_that_fails_after_writing_leaves_the_saga_and_its_sql_alone()
    {
        var id = Guid.NewGuid();
        await publishAndWaitAsync(new StartSqlTxOrder(id, 25));
        await executeAsync($"delete from {Schema}.writes");

        await publishAndWaitAsync(new ShipSqlTxOrder(id, Fail: true));

        (await readWritesAsync()).ShouldBeEmpty();
        (await scalarAsync<bool>($"select shipped from {Schema}.orders where id = '{id}'")).ShouldBeFalse();
        (await scalarAsync<long>($"select count(*) from {Schema}.wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_saga_handler_that_succeeds_updates_the_saga_and_its_sql_together()
    {
        var id = Guid.NewGuid();
        await publishAndWaitAsync(new StartSqlTxOrder(id, 25));
        await executeAsync($"delete from {Schema}.writes");

        await publishAndWaitAsync(new ShipSqlTxOrder(id, Fail: false));

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "order", "saga"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
        (await scalarAsync<bool>($"select shipped from {Schema}.orders where id = '{id}'")).ShouldBeTrue();
    }

    private Task<ITrackedSession> publishAndWaitAsync(object message)
    {
        return _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => _host.MessageBus().PublishAsync(message).AsTask());
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> scalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<List<(string What, long Transaction)>> readWritesAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select what, tx from {Schema}.writes", conn);
        await using var reader = await cmd.ExecuteReaderAsync();

        var writes = new List<(string, long)>();
        while (await reader.ReadAsync())
        {
            writes.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return writes;
    }
}

/// <summary>
/// GH-6886. A saga that is not in the lightweight saga tables cannot join a SQL transaction, and says so at startup
/// </summary>
public class sql_transactions_refused_for_sagas_in_other_storage_6886
{
    [Fact]
    public async Task a_saga_kept_in_memory_is_refused_at_startup()
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    // No message persistence, so the saga is kept in memory
                    opts.Policies.AutoApplySqlTransactions();
                    opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxOrderSaga));
                }).StartAsync();
        });

        var refusal = ex as InvalidOperationException ?? ex.InnerException as InvalidOperationException;
        refusal.ShouldNotBeNull(ex.ToString());
        refusal.Message.ShouldContain(typeof(SqlTxOrderSaga).FullName!);
        refusal.Message.ShouldContain("lightweight saga tables");
    }
}

public record StartSqlTxOrder(Guid Id, decimal Amount);

public record ShipSqlTxOrder(Guid Id, bool Fail);

public record SqlTxOrderStarted(Guid Id);

public class SqlTxShippingFailure : Exception;

#region sample_saga_with_a_sql_transaction

public class SqlTxOrderSaga : Saga
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
    public bool Shipped { get; set; }

    // The new saga, this insert, the "handled" mark and SqlTxOrderStarted all commit
    // in the saga storage's own transaction
    public static async Task<(SqlTxOrderSaga, SqlTxOrderStarted)> Start(StartSqlTxOrder command,
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_saga_6886.orders (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        return (new SqlTxOrderSaga { Id = command.Id, Amount = command.Amount }, new SqlTxOrderStarted(command.Id));
    }

    public async Task Handle(ShipSqlTxOrder command, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        Shipped = true;

        await using var update = new NpgsqlCommand(
            "update sql_tx_saga_6886.orders set shipped = true where id = $1", connection, transaction);
        update.Parameters.AddWithValue(Id);
        await update.ExecuteNonQueryAsync();

        if (command.Fail) throw new SqlTxShippingFailure();
    }
}

#endregion

public static class SqlTxOrderStartedHandler
{
    public static void Handle(SqlTxOrderStarted message)
    {
    }
}
