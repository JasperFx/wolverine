using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6819. AutoApplySqlTransactions() on SQL Server: a handler that takes a SqlConnection and SqlTransaction commits
/// its work, the inbox "handled" mark and the messages it sends together, and leaves nothing behind when it fails
/// </summary>
public class sql_transactions_for_plain_sql_handlers_6819 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_6819";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        SqlServerTxFailingPaymentHandler.Failures = 0;

        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();
                opts.OnException<InvalidOperationException>().RetryOnce().Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SqlServerTxRecordPaymentHandler))
                    .IncludeType(typeof(SqlServerTxFailingPaymentHandler))
                    .IncludeType(typeof(SqlServerTxPaymentRecordedHandler))
                    .IncludeType(typeof(SqlServerTxHandledElsewhereHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync($"create table {Schema}.payments (id uniqueidentifier primary key, amount decimal(10, 2) not null)");
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_work_the_handled_mark_and_the_outgoing_message_all_commit()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new SqlServerTxRecordPayment(id, 10));

        tracked.Executed.MessagesOf<SqlServerTxPaymentRecorded>().Single().Id.ShouldBe(id);
        (await countAsync("payments")).ShouldBe(1);

        var envelope = tracked.Executed.SingleEnvelope<SqlServerTxRecordPayment>();
        (await statusOfAsync(envelope.Id)).ShouldBe(EnvelopeStatus.Handled.ToString());
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        SqlServerTxFailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new SqlServerTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqlServerTxPaymentRecorded>().ShouldBeEmpty();
        (await countAsync("payments")).ShouldBe(0);
        (await countAsync("wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        SqlServerTxFailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new SqlServerTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqlServerTxPaymentRecorded>().Count().ShouldBe(1);
        (await countAsync("payments")).ShouldBe(1);
    }

    // GH-5423 / GH-6866: a paused node that resumes after another node handled its message commits nothing
    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new SqlServerTxHandledElsewhere(id, 10));

        tracked.Discarded.SingleMessage<SqlServerTxHandledElsewhere>().Id.ShouldBe(id);
        tracked.Executed.MessagesOf<SqlServerTxPaymentRecorded>().ShouldBeEmpty();
        (await countAsync("payments")).ShouldBe(0);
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
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> countAsync(string table)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"select count(*) from {Schema}.{table}", conn);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<string?> statusOfAsync(Guid id)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"select status from {Schema}.wolverine_incoming_envelopes where id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (string?)await cmd.ExecuteScalarAsync();
    }
}

public record SqlServerTxRecordPayment(Guid Id, decimal Amount);

public record SqlServerTxPaymentRecorded(Guid Id);

public static class SqlServerTxRecordPaymentHandler
{
    public static async Task<SqlServerTxPaymentRecorded> Handle(SqlServerTxRecordPayment command,
        SqlConnection connection, SqlTransaction transaction)
    {
        await using var insert = new SqlCommand(
            $"insert into {sql_transactions_for_plain_sql_handlers_6819.Schema}.payments (id, amount) values (@id, @amount)",
            connection, transaction);
        insert.Parameters.AddWithValue("id", command.Id);
        insert.Parameters.AddWithValue("amount", command.Amount);
        await insert.ExecuteNonQueryAsync();

        return new SqlServerTxPaymentRecorded(command.Id);
    }
}

public record SqlServerTxFailingPayment(Guid Id, decimal Amount);

public static class SqlServerTxFailingPaymentHandler
{
    public static int Failures;

    public static async Task<SqlServerTxPaymentRecorded> Handle(SqlServerTxFailingPayment command,
        SqlConnection connection, SqlTransaction transaction)
    {
        var recorded = await SqlServerTxRecordPaymentHandler.Handle(
            new SqlServerTxRecordPayment(command.Id, command.Amount), connection, transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class SqlServerTxPaymentRecordedHandler
{
    public static void Handle(SqlServerTxPaymentRecorded message)
    {
    }
}

public record SqlServerTxHandledElsewhere(Guid Id, decimal Amount);

public static class SqlServerTxHandledElsewhereHandler
{
    public static async Task<SqlServerTxPaymentRecorded> Handle(SqlServerTxHandledElsewhere command,
        SqlConnection connection, SqlTransaction transaction, Envelope envelope)
    {
        // What the node that recovered the row did while this one was frozen: handled the message and committed
        await using (var other = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await other.OpenAsync();
            await using var update = new SqlCommand(
                $"update {sql_transactions_for_plain_sql_handlers_6819.Schema}.wolverine_incoming_envelopes set status = 'Handled', owner_id = 0, keep_until = dateadd(day, 1, sysdatetimeoffset()) where id = @id",
                other);
            update.Parameters.AddWithValue("id", envelope.Id);
            (await update.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        return await SqlServerTxRecordPaymentHandler.Handle(
            new SqlServerTxRecordPayment(command.Id, command.Amount), connection, transaction);
    }
}
