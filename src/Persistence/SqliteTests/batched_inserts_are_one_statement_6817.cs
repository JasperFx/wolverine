using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace SqliteTests;

/// <summary>
/// GH-6817. Microsoft.Data.Sqlite binds every parameter of a command against every statement in it, so the
/// statement-per-envelope batched insert cost (envelopes x parameters) lookups, each of which allocates, and a durable
/// inbox drain allocated about 230 KB per message. SQLite now writes a batch of inbox or outbox rows as ONE multi-row
/// insert. These pin the shape and that every row still lands, with the batch still all-or-nothing.
/// </summary>
[Collection("sqlite")]
public class batched_inserts_are_one_statement_6817 : IAsyncLifetime
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(batched_inserts_are_one_statement_6817));
    private IHost theHost = null!;
    private IMessageDatabase theDatabase = null!;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Durability.Mode = DurabilityMode.Solo;
            }).StartAsync();

        await theHost.RebuildAllEnvelopeStorageAsync();
        theDatabase = (IMessageDatabase)theHost.GetRuntime().Storage;
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        _database.Dispose();
    }

    private static Envelope[] envelopes(int count, EnvelopeStatus status)
    {
        return Enumerable.Range(0, count).Select(_ =>
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = status;
            return envelope;
        }).ToArray();
    }

    private static int statementsIn(string sql)
    {
        return sql.Split("insert into", StringSplitOptions.None).Length - 1;
    }

    [Fact]
    public void a_batch_of_inbox_rows_is_one_insert_statement()
    {
        using var command = DatabasePersistence.BuildMultiRowIncomingStorageCommand(
            envelopes(100, EnvelopeStatus.Incoming), theDatabase);

        statementsIn(command.CommandText).ShouldBe(1);
        command.Parameters.Count.ShouldBe(100 * DatabaseConstants.IncomingParametersPerEnvelope);
    }

    [Fact]
    public void a_batch_of_outbox_rows_is_one_insert_statement()
    {
        using var command = DatabasePersistence.BuildMultiRowOutgoingStorageCommand(
            envelopes(100, EnvelopeStatus.Outgoing), 3, theDatabase);

        statementsIn(command.CommandText).ShouldBe(1);
        command.Parameters.Count.ShouldBe(100 * DatabaseConstants.OutgoingParametersPerEnvelope +
                                          DatabaseConstants.OutgoingSharedParameters);
    }

    [Fact]
    public async Task every_row_of_a_transactional_inbox_batch_lands()
    {
        var batch = envelopes(250, EnvelopeStatus.Incoming);

        await using (var conn = await theDatabase.DataSource.OpenConnectionAsync(Token))
        {
            await using var tx = await conn.BeginTransactionAsync(Token);
            await theDatabase.StoreIncomingAsync(tx, batch);
            await tx.CommitAsync(Token);
        }

        var stored = await theDatabase.Admin.AllIncomingAsync();
        stored.Select(x => x.Id).OrderBy(x => x).ShouldBe(batch.Select(x => x.Id).OrderBy(x => x));
        stored.ShouldAllBe(x => x.Destination != null);
    }

    [Fact]
    public async Task every_row_of_an_inbox_batch_lands()
    {
        var batch = envelopes(250, EnvelopeStatus.Incoming);

        await theDatabase.Inbox.StoreIncomingAsync(batch);

        (await theDatabase.Admin.AllIncomingAsync()).Count.ShouldBe(250);
    }

    [Fact]
    public async Task every_row_of_a_transactional_outbox_batch_lands()
    {
        var batch = envelopes(250, EnvelopeStatus.Outgoing);

        await using (var conn = await theDatabase.DataSource.OpenConnectionAsync(Token))
        {
            await using var tx = await conn.BeginTransactionAsync(Token);
            await theDatabase.StoreOutgoingAsync(tx, batch);
            await tx.CommitAsync(Token);
        }

        (await theDatabase.Admin.AllOutgoingAsync()).Select(x => x.Id).OrderBy(x => x)
            .ShouldBe(batch.Select(x => x.Id).OrderBy(x => x));
    }

    [Fact]
    public async Task a_duplicate_in_an_inbox_batch_still_lands_nothing()
    {
        var existing = envelopes(1, EnvelopeStatus.Incoming)[0];
        await theDatabase.Inbox.StoreIncomingAsync(existing);

        var batch = envelopes(20, EnvelopeStatus.Incoming).Append(existing).ToArray();

        await using (var conn = await theDatabase.DataSource.OpenConnectionAsync(Token))
        {
            await using var tx = await conn.BeginTransactionAsync(Token);
            await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(() => theDatabase.StoreIncomingAsync(tx, batch));
            await tx.RollbackAsync(Token);
        }

        (await theDatabase.Admin.AllIncomingAsync()).Select(x => x.Id).ShouldBe([existing.Id]);
    }
}
