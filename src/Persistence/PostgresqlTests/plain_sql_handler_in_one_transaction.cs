using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;

namespace PostgresqlTests;

/// <summary>
///     The middleware that docs/guide/durability/postgresql.md shows for handlers that write with plain SQL: their
///     work, the "handled" mark of the message and the messages they send commit in one transaction
/// </summary>
public class plain_sql_handler_in_one_transaction : IAsyncLifetime
{
    private const string Schema = "plain_sql";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        FailingPaymentHandler.Failures = 0;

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
                    .IncludeType(typeof(RecordPaymentHandler))
                    .IncludeType(typeof(FailingPaymentHandler))
                    .IncludeType(typeof(PaymentRecordedHandler))
                    .IncludeType(typeof(PaymentHandledElsewhereHandler));

                #region sample_applying_plain_sql_transaction_middleware

                // Only the handlers that ask for an NpgsqlTransaction
                opts.Policies.AddMiddleware(typeof(PlainSqlTransaction), chain => chain.HandlerCalls()
                    .Any(call => call.Method.GetParameters().Any(p => p.ParameterType == typeof(NpgsqlTransaction))));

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
                for each row when (new.status = 'Handled' and new.message_type <> '{typeof(PaymentRecorded).ToMessageTypeName()}')
                execute function {Schema}.write_down('handled');
            create trigger sent after insert on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status <> 'Handled' and new.message_type = '{typeof(PaymentRecorded).ToMessageTypeName()}')
                execute function {Schema}.write_down('sent');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task the_work_the_handled_mark_and_the_outgoing_message_commit_in_one_transaction()
    {
        var tracked = await publishAndWaitAsync(new RecordPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<PaymentRecorded>().Count().ShouldBe(1);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "payment", "sent"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task a_handler_that_fails_after_writing_leaves_nothing_behind()
    {
        FailingPaymentHandler.Failures = 2;

        var tracked = await publishAndWaitAsync(new FailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<PaymentRecorded>().ShouldBeEmpty();
        (await readWritesAsync()).ShouldBeEmpty();
        (await countAsync("wolverine_dead_letters")).ShouldBe(1);
    }

    [Fact]
    public async Task a_retry_after_a_failure_saves_everything_once()
    {
        FailingPaymentHandler.Failures = 1;

        var tracked = await publishAndWaitAsync(new FailingPayment(Guid.NewGuid(), 10));

        tracked.Executed.MessagesOf<PaymentRecorded>().Count().ShouldBe(1);

        var writes = await readWritesAsync();
        writes.Select(x => x.What).OrderBy(x => x).ShouldBe(["handled", "payment", "sent"]);
        writes.Select(x => x.Transaction).Distinct().Count().ShouldBe(1);
    }

    // GH-6866. A node paused past StaleNodeTimeout resumes and finishes a message another node already recovered
    // and handled. The handled mark in AfterAsync refuses to commit it, so the payment is not written twice and the
    // envelope is discarded as the duplicate it is
    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await publishAndWaitAsync(new PaymentHandledElsewhere(id, 10));

        tracked.Discarded.SingleMessage<PaymentHandledElsewhere>().Id.ShouldBe(id);
        tracked.Executed.MessagesOf<PaymentRecorded>().ShouldBeEmpty();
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

#region sample_plain_sql_transaction_middleware

public static class PlainSqlTransaction
{
    // Wolverine passes both return values on to the handler and to the methods below
    public static async Task<(NpgsqlConnection, NpgsqlTransaction)> BeforeAsync(MessageContext context,
        CancellationToken cancellation)
    {
        // A single message database. With database-per-tenant storage, Storage is not an IMessageDatabase
        var database = (IMessageDatabase)context.Storage;
        var connection = (NpgsqlConnection)await database.DataSource.OpenConnectionAsync(cancellation);

        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellation);

            // From here on, the messages this handler sends are stored through the same transaction
            await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(database, transaction));

            return (connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // Only runs if the handler succeeded. TimeProvider is the application's clock, the one Wolverine reads too
    public static async Task AfterAsync(MessageContext context, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Envelope envelope, IWolverineRuntime runtime, TimeProvider time,
        CancellationToken cancellation)
    {
        // False when the message did not come through the durable inbox
        var inInbox = envelope.WasPersistedInInbox;

        if (inInbox)
        {
            var database = (IMessageDatabase)context.Storage;
            var keepUntil = time.GetUtcNow().Add(runtime.Options.Durability.KeepAfterMessageHandling);

            await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(connection, transaction, envelope,
                keepUntil, cancellation);
        }

        await transaction.CommitAsync(cancellation);

        // Tells Wolverine that the message is already marked. It sends the stored messages next
        if (inInbox) envelope.Status = EnvelopeStatus.Handled;
    }

    // Closing the connection rolls back a transaction that was not committed
    public static ValueTask FinallyAsync(NpgsqlConnection connection) => connection.DisposeAsync();
}

#endregion

public record RecordPayment(Guid Id, decimal Amount);

public record PaymentRecorded(Guid Id);

#region sample_plain_sql_handler

public static class RecordPaymentHandler
{
    public static async Task<PaymentRecorded> Handle(RecordPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        await using var insert = new NpgsqlCommand(
            "insert into plain_sql.payments (id, amount) values ($1, $2)", connection, transaction);
        insert.Parameters.AddWithValue(command.Id);
        insert.Parameters.AddWithValue(command.Amount);
        await insert.ExecuteNonQueryAsync();

        // Stored in the same transaction, and sent after the commit
        return new PaymentRecorded(command.Id);
    }
}

#endregion

public record FailingPayment(Guid Id, decimal Amount);

public static class FailingPaymentHandler
{
    public static int Failures;

    public static async Task<PaymentRecorded> Handle(FailingPayment command, NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        var recorded = await RecordPaymentHandler.Handle(new RecordPayment(command.Id, command.Amount), connection,
            transaction);

        if (Failures-- > 0) throw new InvalidOperationException("The handler fails after its insert");

        return recorded;
    }
}

public static class PaymentRecordedHandler
{
    public static void Handle(PaymentRecorded message)
    {
    }
}

public record PaymentHandledElsewhere(Guid Id, decimal Amount);

public static class PaymentHandledElsewhereHandler
{
    public static async Task<PaymentRecorded> Handle(PaymentHandledElsewhere command, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Envelope envelope)
    {
        // What the node that recovered the row did while this one was frozen: handled the message and committed
        await using (var other = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await other.OpenAsync();
            await using var update = new NpgsqlCommand(
                "update plain_sql.wolverine_incoming_envelopes set status = 'Handled', owner_id = 0, keep_until = now() + interval '1 day' where id = $1",
                other);
            update.Parameters.AddWithValue(envelope.Id);
            (await update.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        return await RecordPaymentHandler.Handle(new RecordPayment(command.Id, command.Amount), connection,
            transaction);
    }
}
