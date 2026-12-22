using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace PostgresqlTests.Transactions;

/// <summary>
/// GH-6886. A [Deduplicated] handler in a SQL transaction claims its logical id inside that transaction: the claim
/// commits with the handler's work and rolls back with it, so there is no claim to release
/// </summary>
public class sql_transactions_with_deduplication_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_dedup_6886";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        SqlTxDeduplicatedHandler.Reset();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;
                opts.Durability.DeduplicationWindow = 1.Hours();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema);
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();

                // Discard rather than retry, so each send is exactly one handler attempt
                opts.OnException<DivideByZeroException>().Discard();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxDeduplicatedHandler));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync($"""
            create table {Schema}.payments (name text not null);
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger payment after insert on {Schema}.payments
                for each row execute function {Schema}.write_down('payment');
            create trigger claim after insert on {Schema}.wolverine_deduplication_hashed
                for each row execute function {Schema}.write_down('claim');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public void the_claim_is_written_in_the_sql_transaction_and_nothing_is_released()
    {
        _host.GetRuntime().Handlers.HandlerFor<SqlTxDeduplicatedPayment>();
        var code = _host.GetRuntime().Handlers.ChainFor<SqlTxDeduplicatedPayment>()!.SourceCode!;

        code.ShouldContain(".TryClaimDeduplicationIdAsync(");
        code.ShouldNotContain("_messageDeduplicator");
        code.ShouldNotContain("ReleaseAsync");
    }

    [Fact]
    public async Task the_claim_commits_in_the_same_transaction_as_the_work()
    {
        await _host.SendMessageAndWaitAsync(new SqlTxDeduplicatedPayment("first"),
            new DeliveryOptions { DeduplicationId = "invoice-1" });

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["claim", "payment"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task a_replay_of_the_same_id_is_discarded()
    {
        await _host.SendMessageAndWaitAsync(new SqlTxDeduplicatedPayment("first"),
            new DeliveryOptions { DeduplicationId = "invoice-2" });
        await _host.SendMessageAndWaitAsync(new SqlTxDeduplicatedPayment("second"),
            new DeliveryOptions { DeduplicationId = "invoice-2" });

        SqlTxDeduplicatedHandler.Received.ShouldHaveSingleItem().ShouldBe("first");
        (await countAsync("payments")).ShouldBe(1);
        (await countAsync("wolverine_deduplication_hashed")).ShouldBe(1);
    }

    [Fact]
    public async Task a_handler_that_throws_never_claimed_the_id()
    {
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SqlTxDeduplicatedFailure(), new DeliveryOptions { DeduplicationId = "poison" });

        (await countAsync("wolverine_deduplication_hashed")).ShouldBe(0);
        (await countAsync("payments")).ShouldBe(0);

        // Nothing was claimed, so the same id runs again
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SqlTxDeduplicatedFailure(), new DeliveryOptions { DeduplicationId = "poison" });

        SqlTxDeduplicatedHandler.FailedAttempts.ShouldBe(2);
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> countAsync(string table)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select count(*) from {Schema}.{table}", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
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

public record SqlTxDeduplicatedPayment(string Name);

public record SqlTxDeduplicatedFailure;

public static class SqlTxDeduplicatedHandler
{
    public static readonly List<string> Received = [];
    public static int FailedAttempts;

    public static void Reset()
    {
        lock (Received) Received.Clear();
        FailedAttempts = 0;
    }

    #region sample_deduplicated_handler_with_a_sql_transaction

    // The claim on the logical id commits with the insert, or not at all
    [Deduplicated]
    public static async Task Handle(SqlTxDeduplicatedPayment message, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_dedup_6886.payments (name) values ($1)", connection, transaction);
        insert.Parameters.AddWithValue(message.Name);
        await insert.ExecuteNonQueryAsync();

        lock (Received) Received.Add(message.Name);
    }

    #endregion

    [Deduplicated]
    public static async Task Handle(SqlTxDeduplicatedFailure message, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_dedup_6886.payments (name) values ('doomed')", connection, transaction);
        await insert.ExecuteNonQueryAsync();

        Interlocked.Increment(ref FailedAttempts);
        throw new DivideByZeroException();
    }
}
