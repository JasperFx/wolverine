using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Weasel.Core;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.SqlServer;
using Wolverine.SqlServer.Schema;
using Wolverine.Tracking;
using Wolverine.Transports.Local;

namespace SqlServerTests.Persistence;

public class SqlServerMessageStore_with_IdAndDestination_Identity : MessageStoreCompliance
{
    // The schema is dropped so it is rebuilt with the IdAndDestination primary key, and once per test
    // process is enough for that. Dropping it before EVERY test rebuilt the whole Wolverine schema 78
    // times: a median of 2.7s a test against 0.4s for the identical compliance suite in
    // SqlServerMessageStoreTests, ~180s of the CISqlServer budget. ClearAllAsync below resets the rows.
    private static readonly object _schemaLock = new();
    private static Task? _schemaDropped;

    private static async Task dropSchemaAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync("receiver2");
        await conn.CloseAsync();
    }

    public override async Task<IHost> BuildCleanHost()
    {
        Task schemaDropped;
        lock (_schemaLock)
        {
            schemaDropped = _schemaDropped ??= dropSchemaAsync();
        }

        await schemaDropped;

        #region sample_configuring_message_identity_to_use_id_and_destination
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "receiver2");
                
                // This setting changes the internal message storage identity
                opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;

                #endregion

                // Outside the docs sample: every message store compliance host keeps an actor registry
                opts.EnableActorStoreForCompliance();
            })
            .StartAsync();

        var persistence = (IMessageDatabase)host.Services.GetRequiredService<IMessageStore>();
        await persistence.Admin.ClearAllAsync();

        return host;
    }
    
    [Fact]
    public async Task should_have_receive_at_in_primary_keys()
    {
        using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var runtime = theHost.GetRuntime();

        var incoming = await new IncomingEnvelopeTable(runtime.Options.Durability, "receiver2").FetchExistingAsync(conn, TestContext.Current.CancellationToken);
        incoming!.PrimaryKeyColumns.ShouldContain(DatabaseConstants.Id);
        incoming.PrimaryKeyColumns.ShouldContain(DatabaseConstants.ReceivedAt);

        var dlq = await new DeadLettersTable(runtime.Options.Durability, "receiver2").FetchExistingAsync(conn, TestContext.Current.CancellationToken);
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
            new DeleteExpiredEnvelopesOperation(new DbObjectName("receiver2", DatabaseConstants.IncomingTable), hourAgo);
        var batch = new DatabaseOperationBatch((IMessageDatabase)thePersistence, [operation]);
        await theHost.InvokeAsync(batch);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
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

    [Fact]
    public async Task should_reasign_incoming_envelope_to_owner_id()
    {
        await StopTheHostsScheduledJobPollingAsync();

        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        // GH-6434: due to this test's poll only, never to the host's own scheduled job poll. See TestScheduledPoll
        envelope.ScheduledTime = TestPollNow();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        var durabilitySettings = TestPollSettings();

        // See the note on the twin of this test in SqlServerMessageStoreTests -- the live
        // runtime would enqueue this envelope for execution and it would be marked Handled
        // out from under the assertion below. GH-3821.
        var runtime = Substitute.For<IWolverineRuntime>();

        await thePersistence.As<IMessageDatabase>().PollForScheduledMessagesAsync(runtime, NullLogger.Instance, durabilitySettings, TestContext.Current.CancellationToken);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single();

        stored.OwnerId.ShouldBe(durabilitySettings.AssignedNodeNumber);
        stored.Status.ShouldBe(EnvelopeStatus.Incoming);

        // and the poll really did hand the envelope off to be executed
        await runtime.Received().EnqueueDirectlyAsync(Arg.Is<IReadOnlyList<Envelope>>(x => x.Count == 1));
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

}