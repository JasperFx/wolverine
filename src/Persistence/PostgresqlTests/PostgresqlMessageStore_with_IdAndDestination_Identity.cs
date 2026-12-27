using IntegrationTests;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql.Schema;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.RDBMS.Polling;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;

namespace PostgresqlTests;

[Collection("marten")]
public class PostgresqlMessageStore_with_IdAndDestination_Identity : MessageStoreCompliance
{
    // GH-5808. A schema of this class's own. These classes used to share "receiver" with each other and with other
    // suites (the SQS durable compliance fixture rebuilds it, and the IdAndDestination class dropped it), so a suite
    // running alongside against the same database wiped the inbox in the middle of a test.
    private const string SchemaName = "message_store_id_and_destination";

    public override async Task<IHost> BuildCleanHost()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.EnableActorStoreForCompliance();
                opts.Services.AddMarten(x =>
                {
                    x.Connection(Servers.PostgresConnectionString);
                    x.DatabaseSchemaName = SchemaName;
                }).IntegrateWithWolverine();

                opts.ListenAtPort(2345).UseDurableInbox();
                opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;
            }).StartAsync();

        var store = host.Get<IDocumentStore>();
        await store.Advanced.Clean.CompletelyRemoveAllAsync();

        return host;
    }

    // This class leaves its inbox keyed by (id, received_at) and holding rows that share an id, which a
    // default-identity store cannot migrate back to PRIMARY KEY (id). When this schema was the shared 'receiver'
    // one, every test of the default-identity classes then failed with 23505 whenever they ran after this class.
    // It has its own schema now (GH-5808), and it still leaves nothing behind.
    protected override async Task afterHostDisposedAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand($"drop schema if exists {SchemaName} cascade").ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task exists_should_account_for_destination_too()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();
        
        (await thePersistence.Inbox.ExistsAsync(envelope, CancellationToken.None)).ShouldBeFalse();
        
        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        
        (await thePersistence.Inbox.ExistsAsync(envelope, CancellationToken.None)).ShouldBeTrue();

        var envelope2 = ObjectMother.Envelope();
        envelope2.Id = envelope.Id;
        envelope2.Destination = new Uri("stub://different");
        
        (await thePersistence.Inbox.ExistsAsync(envelope2, CancellationToken.None)).ShouldBeFalse();
        await thePersistence.Inbox.StoreIncomingAsync(envelope2);
        (await thePersistence.Inbox.ExistsAsync(envelope2, CancellationToken.None)).ShouldBeTrue();
        (await thePersistence.Inbox.ExistsAsync(envelope, CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task should_have_receive_at_in_primary_keys()
    {
        using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var runtime = theHost.GetRuntime();

        var incoming = await new IncomingEnvelopeTable(runtime.Options.Durability, SchemaName).FetchExistingAsync(conn, TestContext.Current.CancellationToken);
        incoming!.PrimaryKeyColumns.ShouldContain(DatabaseConstants.Id);
        incoming.PrimaryKeyColumns.ShouldContain(DatabaseConstants.ReceivedAt);

        var dlq = await new DeadLettersTable(runtime.Options.Durability, SchemaName).FetchExistingAsync(conn, TestContext.Current.CancellationToken);
        dlq!.PrimaryKeyColumns.ShouldContain(DatabaseConstants.Id);
        dlq.PrimaryKeyColumns.ShouldContain(DatabaseConstants.ReceivedAt);
        
    }



    [Fact]
    public async Task delete_expired_envelopes()
    {
        var envelope = ObjectMother.Envelope();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        var hourAgo = DateTimeOffset.UtcNow.Add(1.Hours());
        var operation =
            new DeleteExpiredEnvelopesOperation(new DbObjectName(SchemaName, DatabaseConstants.IncomingTable), hourAgo);
        var batch = new DatabaseOperationBatch((IMessageDatabase)thePersistence, [operation]);
        await theHost.InvokeAsync(batch);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);

        // Now, let's set the keep until in the past
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task marking_a_batch_as_handled_leaves_the_same_ids_at_another_destination(bool mixedDestinations)
    {
        var here = new Uri("stub://here");
        var elsewhere = new Uri("stub://elsewhere");

        var batch = Enumerable.Range(0, 3).Select(_ => incomingAt(Guid.NewGuid(), here)).ToList();
        var copies = batch.Select(x => incomingAt(x.Id, elsewhere)).ToList();
        foreach (var envelope in batch.Concat(copies)) await thePersistence.Inbox.StoreIncomingAsync(envelope);

        // A batch with two destinations cannot be one statement about one destination
        if (mixedDestinations)
        {
            batch.Add(copies[0]);
            copies.RemoveAt(0);
        }

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(batch);

        foreach (var envelope in batch)
            (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeTrue();
        foreach (var envelope in copies)
            (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeFalse();
    }

    private static Envelope incomingAt(Guid id, Uri destination)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Id = id;
        envelope.Destination = destination;
        envelope.Status = EnvelopeStatus.Incoming;
        return envelope;
    }

    [Fact]
    public async Task move_replayable_error_messages_to_incoming()
    {
        /*
         * Going to start with two error messages in dead letter queue
         * Mark one as Replayable
         * Run the DurabilityAction
         * Replayable message should be moved back to Inbox
         */

        var unReplayableEnvelope = ObjectMother.Envelope();
        var replayableEnvelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(unReplayableEnvelope);
        await thePersistence.Inbox.StoreIncomingAsync(replayableEnvelope);

        var divideByZeroException = new DivideByZeroException("Kaboom!");
        var applicationException = new ApplicationException("Kaboom!");
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(unReplayableEnvelope, divideByZeroException);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(replayableEnvelope, applicationException);

        // make one of the messages(DivideByZeroException) replayable
        await thePersistence
            .DeadLetters
            .MarkDeadLetterEnvelopesAsReplayableAsync(divideByZeroException.GetType().FullName!);

        // run the action
        var operation = new MoveReplayableErrorMessagesToIncomingOperation((IMessageDatabase)thePersistence);
        var batch = new DatabaseOperationBatch((IMessageDatabase)thePersistence, [operation]);
        await theHost.InvokeAsync(batch);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.DeadLetter.ShouldBe(1);
        counts.Incoming.ShouldBe(1);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task move_dead_letter_messages_as_replayable_by_id_to_incoming()
    {
        var unReplayableEnvelope = ObjectMother.Envelope();
        var replayableEnvelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(unReplayableEnvelope);
        await thePersistence.Inbox.StoreIncomingAsync(replayableEnvelope);

        var divideByZeroException = new DivideByZeroException("Kaboom!");
        var applicationException = new ApplicationException("Kaboom!");
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(unReplayableEnvelope, divideByZeroException);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(replayableEnvelope, applicationException);

        await thePersistence
            .DeadLetters
            .MarkDeadLetterEnvelopesAsReplayableAsync([replayableEnvelope.Id]);

        var operation = new MoveReplayableErrorMessagesToIncomingOperation((IMessageDatabase)thePersistence);
        var batch = new DatabaseOperationBatch((IMessageDatabase)thePersistence, [operation]);
        await theHost.InvokeAsync(batch);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.DeadLetter.ShouldBe(1);
        counts.Incoming.ShouldBe(1);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
    }
}