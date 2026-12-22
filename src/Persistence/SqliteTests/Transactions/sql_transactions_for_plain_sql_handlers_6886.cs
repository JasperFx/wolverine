using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace SqliteTests.Transactions;

/// <summary>
/// GH-6886. AutoApplySqlTransactions() on SQLite: a handler that takes a SqliteConnection and SqliteTransaction
/// commits its work, the inbox "handled" mark and the messages it sends together, and leaves nothing behind when it
/// fails
/// </summary>
public class sql_transactions_for_plain_sql_handlers_6886 : IAsyncLifetime
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase("sql_tx_6886");
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        SqliteTxFailingPaymentHandler.Failures = 0;

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();
                opts.OnException<InvalidOperationException>().RetryOnce().Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SqliteTxRecordPaymentHandler))
                    .IncludeType(typeof(SqliteTxFailingPaymentHandler))
                    .IncludeType(typeof(SqliteTxPaymentRecordedHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync("create table payments (id text primary key, amount real not null)");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task the_work_the_handled_mark_and_the_outgoing_message_all_commit()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new SqliteTxRecordPayment(id, 10));

        tracked.Executed.MessagesOf<SqliteTxPaymentRecorded>().Single().Id.ShouldBe(id);
        (await countAsync("payments")).ShouldBe(1);

        var envelope = tracked.Executed.SingleEnvelope<SqliteTxRecordPayment>();
        var incoming = await _host.GetRuntime().Storage.Admin.AllIncomingAsync();
        incoming.Single(x => x.Id == envelope.Id).Status.ShouldBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        SqliteTxFailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new SqliteTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqliteTxPaymentRecorded>().ShouldBeEmpty();
        (await countAsync("payments")).ShouldBe(0);
        (await countAsync("wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        SqliteTxFailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new SqliteTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqliteTxPaymentRecorded>().Count().ShouldBe(1);
        (await countAsync("payments")).ShouldBe(1);
    }

    private Task<ITrackedSession> publishAndWaitAsync(object message)
    {
        return _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync(_ => _host.MessageBus().PublishAsync(message).AsTask());
    }

    private async Task executeAsync(string sql)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> countAsync(string table)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select count(*) from {table}";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}

public record SqliteTxRecordPayment(Guid Id, decimal Amount);

public record SqliteTxPaymentRecorded(Guid Id);

public static class SqliteTxRecordPaymentHandler
{
    public static async Task<SqliteTxPaymentRecorded> Handle(SqliteTxRecordPayment command,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "insert into payments (id, amount) values (@id, @amount)";
        insert.Parameters.AddWithValue("id", command.Id.ToString());
        insert.Parameters.AddWithValue("amount", command.Amount);
        await insert.ExecuteNonQueryAsync();

        return new SqliteTxPaymentRecorded(command.Id);
    }
}

public record SqliteTxFailingPayment(Guid Id, decimal Amount);

public static class SqliteTxFailingPaymentHandler
{
    public static int Failures;

    public static async Task<SqliteTxPaymentRecorded> Handle(SqliteTxFailingPayment command,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var recorded = await SqliteTxRecordPaymentHandler.Handle(
            new SqliteTxRecordPayment(command.Id, command.Amount), connection, transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class SqliteTxPaymentRecordedHandler
{
    public static void Handle(SqliteTxPaymentRecorded message)
    {
    }
}
