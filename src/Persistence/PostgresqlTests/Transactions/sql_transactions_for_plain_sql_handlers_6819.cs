using System.Data.Common;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace PostgresqlTests.Transactions;

/// <summary>
/// GH-6819. AutoApplySqlTransactions() gives a handler that takes an NpgsqlConnection and NpgsqlTransaction one
/// transaction for its work, the inbox "handled" mark and the messages it sends, with no middleware of its own
/// </summary>
public class sql_transactions_for_plain_sql_handlers_6819 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_6819";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        SqlTxFailingPaymentHandler.Failures = 0;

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
                opts.Policies.UseDurableLocalQueues();
                opts.OnException<InvalidOperationException>().RetryOnce().Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(SqlTxRecordPaymentHandler))
                    .IncludeType(typeof(SqlTxFailingPaymentHandler))
                    .IncludeType(typeof(SqlTxPaymentRecordedHandler))
                    .IncludeType(typeof(SqlTxHandledElsewhereHandler));

                #region sample_auto_apply_sql_transactions

                // Every handler that takes a DbConnection or DbTransaction, or a provider's
                // own type like NpgsqlTransaction, runs in one database transaction
                opts.Policies.AutoApplySqlTransactions();

                #endregion

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        // Writes down the database transaction of each of the three writes
        await executeAsync($"""
            create table {Schema}.payments (id uuid primary key, amount numeric not null);
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger payment after insert on {Schema}.payments
                for each row execute function {Schema}.write_down('payment');
            create trigger handled after insert or update on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status = 'Handled' and new.message_type <> '{typeof(SqlTxPaymentRecorded).ToMessageTypeName()}')
                execute function {Schema}.write_down('handled');
            create trigger sent after insert on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status <> 'Handled' and new.message_type = '{typeof(SqlTxPaymentRecorded).ToMessageTypeName()}')
                execute function {Schema}.write_down('sent');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_work_the_handled_mark_and_the_outgoing_message_commit_in_one_transaction()
    {
        var tracked = await publishAndWaitAsync(new SqlTxRecordPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqlTxPaymentRecorded>().Count().ShouldBe(1);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "payment", "sent"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        SqlTxFailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new SqlTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqlTxPaymentRecorded>().ShouldBeEmpty();
        (await readWritesAsync()).ShouldBeEmpty();
        (await countAsync("wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        SqlTxFailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new SqlTxFailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<SqlTxPaymentRecorded>().Count().ShouldBe(1);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "payment", "sent"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    // GH-5423 / GH-6866: a paused node that resumes after another node handled its message commits nothing
    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new SqlTxHandledElsewhere(id, 10));

        tracked.Discarded.SingleMessage<SqlTxHandledElsewhere>().Id.ShouldBe(id);
        tracked.Executed.MessagesOf<SqlTxPaymentRecorded>().ShouldBeEmpty();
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

/// <summary>
/// GH-6819. [SqlTransaction] on one handler, with the ADO.NET base types, and eager idempotency on a buffered queue:
/// the Handled row that records the message commits or rolls back with the handler's work
/// </summary>
public class sql_transaction_attribute_with_eager_idempotency_6819 : IAsyncLifetime
{
    internal const string Schema = "sql_tx_eager_6819";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        SqlTxFailsTheFirstTimeHandler.Reset();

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
                opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);

                // What a broker's requeue looks like from here: this attempt is over, and a fresh delivery of the
                // same message comes later
                opts.OnException<SqlTxFirstAttemptFailure>().Discard();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SqlTxFailsTheFirstTimeHandler));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"create table {Schema}.payments (id uuid not null, amount numeric not null)", conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_redelivery_after_a_failed_attempt_is_handled_and_then_deduplicated()
    {
        var id = Guid.NewGuid();
        var tracked = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new SqlTxFailsTheFirstTime(id));

        // The failed attempt rolled back its payment and its Handled row alike
        var envelope = tracked.Discarded.SingleEnvelope<SqlTxFailsTheFirstTime>();
        (await countPaymentsAsync(id)).ShouldBe(0);

        var circuit = _host.GetRuntime().Endpoints.FindListenerCircuit(envelope.Destination!)!;

        // The broker delivers it again: handled this time
        var redelivered = await redeliverAsync(circuit, envelope);
        redelivered.Discarded.Envelopes().ShouldBeEmpty();
        (await countPaymentsAsync(id)).ShouldBe(1);

        // ...and once it HAS been handled, a further delivery really is a duplicate
        var duplicate = await redeliverAsync(circuit, envelope);
        duplicate.Discarded.SingleEnvelope<SqlTxFailsTheFirstTime>().ShouldNotBeNull();
        (await countPaymentsAsync(id)).ShouldBe(1);
    }

    private Task<ITrackedSession> redeliverAsync(IListenerCircuit circuit, Envelope envelope)
    {
        return _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync(_ =>
            {
                envelope.WasPersistedInInbox = false;
                envelope.Status = EnvelopeStatus.Incoming;
                envelope.Attempts = 0;
                return circuit.EnqueueDirectlyAsync([envelope]);
            });
    }

    private static async Task<long> countPaymentsAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select count(*) from {Schema}.payments where id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}

public record SqlTxRecordPayment(Guid Id, decimal Amount);

public record SqlTxPaymentRecorded(Guid Id);

#region sample_handler_with_a_sql_transaction

public static class SqlTxRecordPaymentHandler
{
    // Wolverine opens the connection and transaction, and commits this work, the
    // "handled" mark of the message and the outgoing PaymentRecorded together
    public static async Task<SqlTxPaymentRecorded> Handle(SqlTxRecordPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into sql_tx_6819.payments (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        return new SqlTxPaymentRecorded(command.Id);
    }
}

#endregion

public record SqlTxFailingPayment(Guid Id, decimal Amount);

public static class SqlTxFailingPaymentHandler
{
    public static int Failures;

    public static async Task<SqlTxPaymentRecorded> Handle(SqlTxFailingPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        var recorded = await SqlTxRecordPaymentHandler.Handle(new SqlTxRecordPayment(command.Id, command.Amount),
            connection, transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class SqlTxPaymentRecordedHandler
{
    public static void Handle(SqlTxPaymentRecorded message)
    {
    }
}

public record SqlTxHandledElsewhere(Guid Id, decimal Amount);

public static class SqlTxHandledElsewhereHandler
{
    public static async Task<SqlTxPaymentRecorded> Handle(SqlTxHandledElsewhere command, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Envelope envelope)
    {
        // What the node that recovered the row did while this one was frozen: handled the message and committed
        await using (var other = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await other.OpenAsync();
            await using var update = new NpgsqlCommand(
                $"update {sql_transactions_for_plain_sql_handlers_6819.Schema}.wolverine_incoming_envelopes set status = 'Handled', owner_id = 0, keep_until = now() + interval '1 day' where id = $1",
                other);
            update.Parameters.AddWithValue(envelope.Id);
            (await update.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        return await SqlTxRecordPaymentHandler.Handle(new SqlTxRecordPayment(command.Id, command.Amount), connection,
            transaction);
    }
}

public record SqlTxFailsTheFirstTime(Guid Id);

public class SqlTxFirstAttemptFailure : Exception;

public static class SqlTxFailsTheFirstTimeHandler
{
    private static readonly Dictionary<Guid, int> _attempts = new();

    public static void Reset()
    {
        lock (_attempts) _attempts.Clear();
    }

    #region sample_sql_transaction_attribute

    // Just this handler. DbConnection and DbTransaction work as well as the provider's own types
    [SqlTransaction]
    public static async Task Handle(SqlTxFailsTheFirstTime message, DbConnection connection,
        DbTransaction transaction)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "insert into sql_tx_eager_6819.payments (id, amount) values (@id, 10)";
        var id = insert.CreateParameter();
        id.ParameterName = "id";
        id.Value = message.Id;
        insert.Parameters.Add(id);
        await insert.ExecuteNonQueryAsync();

        lock (_attempts)
        {
            var attempt = _attempts[message.Id] = _attempts.GetValueOrDefault(message.Id) + 1;
            if (attempt == 1) throw new SqlTxFirstAttemptFailure();
        }
    }

    #endregion
}
