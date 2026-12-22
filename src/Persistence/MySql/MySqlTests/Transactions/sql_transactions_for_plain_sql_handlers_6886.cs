using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using MySqlConnector;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.MySql;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace MySqlTests.Transactions;

/// <summary>
/// GH-6886. AutoApplySqlTransactions() on MySQL: a handler that takes a MySqlConnection and MySqlTransaction commits
/// its work, the inbox "handled" mark and the messages it sends together, and leaves nothing behind when it fails
/// </summary>
[Collection("mysql")]
public class sql_transactions_for_plain_sql_handlers_6886 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_6886";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        MySqlTxFailingPaymentHandler.Failures = 0;

        await executeAsync($"DROP DATABASE IF EXISTS `{Schema}`");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, Schema);
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();
                opts.OnException<InvalidOperationException>().RetryOnce().Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(MySqlTxRecordPaymentHandler))
                    .IncludeType(typeof(MySqlTxFailingPaymentHandler))
                    .IncludeType(typeof(MySqlTxPaymentRecordedHandler))
                    .IncludeType(typeof(MySqlTxHandledElsewhereHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync(
            $"CREATE TABLE `{Schema}`.`payments` (id char(36) primary key, amount decimal(10, 2) not null)");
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
        var tracked = await publishAndWaitAsync(new MySqlTxRecordPayment(id, 10));

        tracked.Executed.MessagesOf<MySqlTxPaymentRecorded>().Single().Id.ShouldBe(id);
        (await countAsync("payments")).ShouldBe(1);

        var envelope = tracked.Executed.SingleEnvelope<MySqlTxRecordPayment>();
        (await statusOfAsync(envelope.Id)).ShouldBe(EnvelopeStatus.Handled.ToString());
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        MySqlTxFailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new MySqlTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<MySqlTxPaymentRecorded>().ShouldBeEmpty();
        (await countAsync("payments")).ShouldBe(0);
        (await countAsync("wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        MySqlTxFailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new MySqlTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<MySqlTxPaymentRecorded>().Count().ShouldBe(1);
        (await countAsync("payments")).ShouldBe(1);
    }

    // GH-5423 / GH-6866: a paused node that resumes after another node handled its message commits nothing
    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new MySqlTxHandledElsewhere(id, 10));

        tracked.Discarded.SingleMessage<MySqlTxHandledElsewhere>().Id.ShouldBe(id);
        tracked.Executed.MessagesOf<MySqlTxPaymentRecorded>().ShouldBeEmpty();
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
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> countAsync(string table)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand($"select count(*) from `{Schema}`.`{table}`", conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string?> statusOfAsync(Guid id)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand(
            $"select status from `{Schema}`.`wolverine_incoming_envelopes` where id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        return (string?)await cmd.ExecuteScalarAsync();
    }
}

public record MySqlTxRecordPayment(Guid Id, decimal Amount);

public record MySqlTxPaymentRecorded(Guid Id);

public static class MySqlTxRecordPaymentHandler
{
    public static async Task<MySqlTxPaymentRecorded> Handle(MySqlTxRecordPayment command,
        MySqlConnection connection, MySqlTransaction transaction)
    {
        await using var insert = new MySqlCommand(
            $"insert into `{sql_transactions_for_plain_sql_handlers_6886.Schema}`.`payments` (id, amount) values (@id, @amount)",
            connection, transaction);
        insert.Parameters.AddWithValue("id", command.Id.ToString());
        insert.Parameters.AddWithValue("amount", command.Amount);
        await insert.ExecuteNonQueryAsync();

        return new MySqlTxPaymentRecorded(command.Id);
    }
}

public record MySqlTxFailingPayment(Guid Id, decimal Amount);

public static class MySqlTxFailingPaymentHandler
{
    public static int Failures;

    public static async Task<MySqlTxPaymentRecorded> Handle(MySqlTxFailingPayment command,
        MySqlConnection connection, MySqlTransaction transaction)
    {
        var recorded = await MySqlTxRecordPaymentHandler.Handle(
            new MySqlTxRecordPayment(command.Id, command.Amount), connection, transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class MySqlTxPaymentRecordedHandler
{
    public static void Handle(MySqlTxPaymentRecorded message)
    {
    }
}

public record MySqlTxHandledElsewhere(Guid Id, decimal Amount);

public static class MySqlTxHandledElsewhereHandler
{
    public static async Task<MySqlTxPaymentRecorded> Handle(MySqlTxHandledElsewhere command,
        MySqlConnection connection, MySqlTransaction transaction, Envelope envelope)
    {
        // What the node that recovered the row did while this one was frozen: handled the message and committed
        await using (var other = new MySqlConnection(Servers.MySqlConnectionString))
        {
            await other.OpenAsync();
            await using var update = new MySqlCommand(
                $"update `{sql_transactions_for_plain_sql_handlers_6886.Schema}`.`wolverine_incoming_envelopes` set status = 'Handled', owner_id = 0, keep_until = date_add(utc_timestamp(), interval 1 day) where id = @id",
                other);
            update.Parameters.AddWithValue("id", envelope.Id);
            (await update.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        return await MySqlTxRecordPaymentHandler.Handle(
            new MySqlTxRecordPayment(command.Id, command.Amount), connection, transaction);
    }
}
