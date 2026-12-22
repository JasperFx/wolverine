using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Oracle;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace OracleTests.Transactions;

/// <summary>
/// GH-6886. AutoApplySqlTransactions() on Oracle: a handler that takes an OracleConnection and OracleTransaction
/// commits its work, the inbox "handled" mark and the messages it sends together, and leaves nothing behind when it
/// fails
/// </summary>
[Collection("oracle")]
public class sql_transactions_for_plain_sql_handlers_6886 : IAsyncLifetime
{
    internal const string Table = "WOLVERINE.SQLTX_PAYMENTS_6886";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        OracleTxFailingPaymentHandler.Failures = 0;

        await executeAsync(
            $"BEGIN EXECUTE IMMEDIATE 'DROP TABLE {Table}'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;");
        await executeAsync($"CREATE TABLE {Table} (id VARCHAR2(36) PRIMARY KEY, amount NUMBER(10, 2) NOT NULL)");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplySqlTransactions();
                opts.OnException<InvalidOperationException>().RetryOnce().Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(OracleTxRecordPaymentHandler))
                    .IncludeType(typeof(OracleTxFailingPaymentHandler))
                    .IncludeType(typeof(OracleTxPaymentRecordedHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.GetRuntime().Storage.Admin.ClearAllAsync();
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
        var tracked = await publishAndWaitAsync(new OracleTxRecordPayment(id, 10));

        tracked.Executed.MessagesOf<OracleTxPaymentRecorded>().Single().Id.ShouldBe(id);
        (await countAsync(Table)).ShouldBe(1);

        var envelope = tracked.Executed.SingleEnvelope<OracleTxRecordPayment>();
        var incoming = await _host.GetRuntime().Storage.Admin.AllIncomingAsync();
        incoming.Single(x => x.Id == envelope.Id).Status.ShouldBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        OracleTxFailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new OracleTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<OracleTxPaymentRecorded>().ShouldBeEmpty();
        (await countAsync(Table)).ShouldBe(0);
        (await countAsync("WOLVERINE.WOLVERINE_DEAD_LETTERS")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        OracleTxFailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new OracleTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<OracleTxPaymentRecorded>().Count().ShouldBe(1);
        (await countAsync(Table)).ShouldBe(1);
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
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        await using var cmd = new OracleCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> countAsync(string table)
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        await using var cmd = new OracleCommand($"SELECT COUNT(*) FROM {table}", conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}

public record OracleTxRecordPayment(Guid Id, decimal Amount);

public record OracleTxPaymentRecorded(Guid Id);

public static class OracleTxRecordPaymentHandler
{
    public static async Task<OracleTxPaymentRecorded> Handle(OracleTxRecordPayment command,
        OracleConnection connection, OracleTransaction transaction)
    {
        await using var insert = new OracleCommand(
            $"INSERT INTO {sql_transactions_for_plain_sql_handlers_6886.Table} (id, amount) VALUES (:id, :amount)",
            connection) { Transaction = transaction, BindByName = true };
        insert.Parameters.Add(new OracleParameter("id", command.Id.ToString()));
        insert.Parameters.Add(new OracleParameter("amount", command.Amount));
        await insert.ExecuteNonQueryAsync();

        return new OracleTxPaymentRecorded(command.Id);
    }
}

public record OracleTxFailingPayment(Guid Id, decimal Amount);

public static class OracleTxFailingPaymentHandler
{
    public static int Failures;

    public static async Task<OracleTxPaymentRecorded> Handle(OracleTxFailingPayment command,
        OracleConnection connection, OracleTransaction transaction)
    {
        var recorded = await OracleTxRecordPaymentHandler.Handle(
            new OracleTxRecordPayment(command.Id, command.Amount), connection, transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class OracleTxPaymentRecordedHandler
{
    public static void Handle(OracleTxPaymentRecorded message)
    {
    }
}
