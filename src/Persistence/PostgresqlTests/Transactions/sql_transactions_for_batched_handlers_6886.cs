using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace PostgresqlTests.Transactions;

/// <summary>
/// GH-6886. A batched message handler that takes an NpgsqlConnection and NpgsqlTransaction writes the whole batch in
/// one transaction, and the "handled" mark of every member's inbox row commits in it too
/// </summary>
public class sql_transactions_for_batched_handlers_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_batch_6886";
    private IHost _host = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        SqlTxBatchItemHandler.Reset();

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

                // Each item has its own inbox row...
                opts.PublishMessage<SqlTxBatchItem>().ToLocalQueue("sql-tx-items").UseDurableInbox();

                // ...and the items are handled in batches
                opts.BatchMessagesOf<SqlTxBatchItem>(batching =>
                {
                    batching.BatchSize = 100;
                    batching.TriggerTime = 250.Milliseconds();
                }).Sequential();

                opts.Policies.AutoApplySqlTransactions();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxBatchItemHandler));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync($"""
            create table {Schema}.items (id uuid primary key);
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger item after insert on {Schema}.items
                for each row execute function {Schema}.write_down('item');
            create trigger handled after update on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status = 'Handled' and old.status <> 'Handled')
                execute function {Schema}.write_down('handled');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_batch_and_every_members_handled_mark_commit_in_one_transaction()
    {
        for (var i = 0; i < 5; i++)
        {
            await _host.MessageBus().PublishAsync(new SqlTxBatchItem(Guid.NewGuid()));
        }

        var writes = await waitForWritesAsync(10);

        writes.Count(x => x.What == "item").ShouldBe(5);
        writes.Count(x => x.What == "handled").ShouldBe(5);

        // One batch, so one transaction
        SqlTxBatchItemHandler.Batches.ShouldBe(1);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    private static async Task<List<(string What, long Transaction)>> waitForWritesAsync(int expected)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            var writes = await readWritesAsync();
            if (writes.Count >= expected || DateTimeOffset.UtcNow > deadline) return writes;
            await Task.Delay(100.Milliseconds(), Token);
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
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

public record SqlTxBatchItem(Guid Id);

#region sample_batch_handler_with_a_sql_transaction

public static class SqlTxBatchItemHandler
{
    private static int _batches;
    public static int Batches => _batches;
    public static void Reset() => _batches = 0;

    // The whole batch in one transaction, along with the "handled" mark of every item
    public static async Task Handle(SqlTxBatchItem[] items, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        Interlocked.Increment(ref _batches);

        foreach (var item in items)
        {
            await using var insert = new NpgsqlCommand(
                "insert into sql_tx_batch_6886.items (id) values ($1)", connection, transaction);
            insert.Parameters.AddWithValue(item.Id);
            await insert.ExecuteNonQueryAsync();
        }
    }
}

#endregion
