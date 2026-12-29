using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Oracle.ManagedDataAccess.Client;
using NSubstitute;
using Shouldly;
using Weasel.Oracle;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Oracle;
using Wolverine.Oracle.Transport;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Tracking;
using Xunit;
namespace OracleTests.Transport;

[Collection("oracle")]
public class basic_functionality : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;

    public basic_functionality(ITestOutputHelper output)
    {
        _output = output;
    }

    private IHost theHost = null!;
    private OracleTransport theTransport = null!;
    private OracleQueue theQueue = null!;
    private IMessageStore theMessageStore = null!;
    private WolverineRuntime theRuntime = null!;

    public async ValueTask InitializeAsync()
    {
        // Clean the schema
        var dataSource = new OracleDataSource(Servers.OracleConnectionString);
        await using var conn = await dataSource.OpenConnectionAsync();
        try
        {
            // Drop queue tables if they exist
            try
            {
                await using var cmd = conn.CreateCommand("DROP TABLE WOLVERINE.WOLVERINE_QUEUE_ONE CASCADE CONSTRAINTS");
                await cmd.ExecuteNonQueryAsync();
            }
            catch (OracleException) { /* table doesn't exist */ }

            try
            {
                await using var cmd = conn.CreateCommand("DROP TABLE WOLVERINE.WOLVERINE_QUEUE_ONE_SCHEDULED CASCADE CONSTRAINTS");
                await cmd.ExecuteNonQueryAsync();
            }
            catch (OracleException) { /* table doesn't exist */ }
        }
        finally
        {
            await conn.CloseAsync();
        }

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE")
                    .EnableMessageTransport();
                opts.ListenToOracleQueue("one");
                opts.Durability.Mode = DurabilityMode.Solo;
            }).StartAsync();

        theTransport = theHost.GetRuntime().Options.Transports.GetOrCreate<OracleTransport>();
        theQueue = theTransport.Queues["one"];

        theMessageStore = theHost.GetRuntime().Storage;

        // The Oracle tests share one schema, and several assertions here count the whole store. Other classes
        // leave rows behind, e.g. outgoing_move_path_4371's stored outgoing envelopes
        await theMessageStore.Admin.ClearAllAsync();

        theRuntime = theHost.GetRuntime();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task connect_smoke_test()
    {
        await theTransport.ConnectAsync(theHost.GetRuntime());
    }

    [Fact]
    public async Task purge_queue_smoke_test()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);
    }

    [Fact]
    public async Task check_queue_smoke_test()
    {
        (await theQueue.CheckAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task teardown_and_setup()
    {
        await theQueue.TeardownAsync(NullLogger.Instance);
        await theQueue.SetupAsync(NullLogger.Instance);
    }

    [Fact]
    public async Task send_not_scheduled_smoke_test()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);

        var envelope = ObjectMother.Envelope();
        envelope.DeliverBy = DateTimeOffset.UtcNow.AddHours(1);
        await theQueue.SendAsync(envelope);

        (await theQueue.CountAsync()).ShouldBe(1);
        (await theQueue.ScheduledCountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task send_not_scheduled_is_idempotent_smoke_test()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);

        var envelope = ObjectMother.Envelope();
        envelope.DeliverBy = DateTimeOffset.UtcNow.AddHours(1);
        await theQueue.SendAsync(envelope);
        await theQueue.SendAsync(envelope);
        await theQueue.SendAsync(envelope);

        (await theQueue.CountAsync()).ShouldBe(1);
        (await theQueue.ScheduledCountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task send_scheduled_smoke_test()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);

        var envelope = ObjectMother.Envelope();
        envelope.ScheduleDelay = 1.Hours();
        envelope.IsScheduledForLater(DateTimeOffset.UtcNow).ShouldBeTrue();
        envelope.DeliverBy = DateTimeOffset.UtcNow.AddHours(1);
        await theQueue.SendAsync(envelope);

        (await theQueue.CountAsync()).ShouldBe(0);
        (await theQueue.ScheduledCountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task does_fine_with_double_schedule()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);

        var envelope = ObjectMother.Envelope();
        envelope.ScheduleDelay = 1.Hours();
        envelope.IsScheduledForLater(DateTimeOffset.UtcNow).ShouldBeTrue();
        envelope.DeliverBy = DateTimeOffset.UtcNow.AddHours(1);
        await theQueue.SendAsync(envelope);

        // Does not blow up
        await theQueue.SendAsync(envelope);
        await theQueue.SendAsync(envelope);

        (await theQueue.CountAsync()).ShouldBe(0);
        (await theQueue.ScheduledCountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task move_from_outgoing_to_queue_async()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);
        (await theQueue.CountAsync()).ShouldBe(0);

        var envelope = ObjectMother.Envelope();
        await theMessageStore.Outbox.StoreOutgoingAsync(envelope, 0);

        await new OracleQueueSender(theQueue).MoveFromOutgoingToQueueAsync(envelope, CancellationToken.None);

        (await theQueue.CountAsync()).ShouldBe(1);

        var stats = await theMessageStore.Admin.FetchCountsAsync();
        stats.Outgoing.ShouldBe(0);
    }

    [Fact]
    public async Task move_from_outgoing_to_scheduled_async()
    {
        await theQueue.PurgeAsync(NullLogger.Instance);
        (await theQueue.CountAsync()).ShouldBe(0);

        var envelope = ObjectMother.Envelope();
        envelope.ScheduleDelay = 1.Hours();
        envelope.IsScheduledForLater(DateTimeOffset.UtcNow).ShouldBeTrue();
        await theMessageStore.Outbox.StoreOutgoingAsync(envelope, 0);

        await new OracleQueueSender(theQueue).MoveFromOutgoingToScheduledAsync(envelope, CancellationToken.None);

        (await theQueue.ScheduledCountAsync()).ShouldBe(1);

        var stats = await theMessageStore.Admin.FetchCountsAsync();
        stats.Outgoing.ShouldBe(0);
    }

    /// <summary>
    /// GH-6156. When the scheduled row already exists, the move only has to retire the outgoing row. That cleanup
    /// used to run on a second connection while the move's own transaction still held the outgoing row's lock (its
    /// SELECT ... FOR UPDATE), so the delete waited on that lock forever. Bounded here so that a hang fails the test
    /// instead of the suite.
    ///
    /// <para>
    /// The scheduled write is a MERGE, which updates a row it can see, so ORA-00001 only comes from a scheduled row
    /// another transaction inserted and had not committed when the MERGE looked: the MERGE inserts too, waits on that
    /// transaction's index entry, and fails once it commits. That race is set up here with a second connection
    /// </para>
    /// </summary>
    [Fact]
    public async Task move_from_outgoing_to_scheduled_when_the_scheduled_row_already_exists()
    {
        var ct = TestContext.Current.CancellationToken;
        await theQueue.PurgeAsync(NullLogger.Instance);

        var envelope = ObjectMother.Envelope();
        envelope.ScheduleDelay = 1.Hours();
        await theMessageStore.Outbox.StoreOutgoingAsync(envelope, 0);

        // Another transaction writes the scheduled row first, and has not committed yet
        var dataSource = new OracleDataSource(Servers.OracleConnectionString);
        await using var other = await dataSource.OpenConnectionAsync(ct);
        await using var otherTx = (OracleTransaction)await other.BeginTransactionAsync(ct);
        await using (var insert = other.CreateCommand(
                         $"INSERT INTO {theQueue.ScheduledTable.Identifier.QualifiedName} (id, body, message_type, execution_time) " +
                         "VALUES (:id, :body, :type, :time)"))
        {
            insert.Transaction = otherTx;
            insert.BindByName = true;
            insert.With("id", envelope.Id);
            insert.Parameters.Add(new OracleParameter("body", OracleDbType.Blob) { Value = new byte[] { 1, 2, 3 } });
            insert.With("type", envelope.MessageType!);
            insert.Parameters.Add(new OracleParameter("time", OracleDbType.TimeStampTZ)
                { Value = envelope.ScheduledTime!.Value });
            await insert.ExecuteNonQueryAsync(ct);
        }

        using var timeout = new CancellationTokenSource(30.Seconds());
        var sender = new OracleQueueSender(theQueue);
        var move = Task.Run(() => sender.MoveFromOutgoingToScheduledAsync(envelope, timeout.Token), timeout.Token);

        // The move's MERGE cannot see the uncommitted row, so it inserts and waits on the other transaction
        (await SpecAssert.ContinuallyAsync(() => !move.IsCompleted, 2.Seconds(), cancellation: ct))
            .ShouldBeTrue("The move should be waiting on the other transaction's scheduled row");

        // Committed, the MERGE's insert fails with ORA-00001
        await otherTx.CommitAsync(ct);

        await move.WaitAsync(30.Seconds(), ct);

        (await theQueue.ScheduledCountAsync()).ShouldBe(1);

        var stats = await theMessageStore.Admin.FetchCountsAsync();
        stats.Outgoing.ShouldBe(0, "The duplicate means the message is already scheduled, so the outgoing row is retired");
    }
}
