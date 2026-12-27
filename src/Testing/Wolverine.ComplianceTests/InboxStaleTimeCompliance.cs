using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using JasperFx.Resources;
using NSubstitute;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.RDBMS.Polling;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-5022. <see cref="DurabilitySettings.InboxStaleTime" /> releases an owned inbox row once its <c>timestamp</c>
/// is older than the setting. That column was only ever its insert default, so it measured how long ago the row
/// was first written, not how long it has been stuck: a durable retry or a recovered row that a node had only
/// just claimed was released again at once, and handed back with the same old timestamp every recovery cycle.
/// Claiming a row -- recovery reassignment, or promoting a due scheduled envelope -- now restarts its clock, and
/// the sweep only releases rows that are waiting to run (status Incoming).
/// </summary>
/// <remarks>
/// The host a subclass builds must set <c>InboxStaleTime</c> (to anything over a few minutes); the column only
/// exists then.
/// </remarks>
public abstract class InboxStaleTimeCompliance : IAsyncLifetime
{
    private const int ClaimingNode = 5;

    protected IHost theHost = null!;
    protected IMessageStore theStore = null!;

    public abstract Task<IHost> BuildCleanHost();

    /// <summary>
    /// Move the envelope's inbox <c>timestamp</c> back by <paramref name="age" />, as if it had been written then
    /// </summary>
    public abstract Task BackdateAsync(Envelope envelope, TimeSpan age);

    public async ValueTask InitializeAsync()
    {
        theHost = await BuildCleanHost();
        await theHost.ResetResourceState();

        theStore = theHost.GetRuntime().Storage;
        theHost.GetRuntime().Options.Durability.InboxStaleTime.ShouldNotBeNull();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private TimeSpan longerThanTheStaleTime =>
        theHost.GetRuntime().Options.Durability.InboxStaleTime!.Value.Add(1.Hours());

    private async Task runTheStaleSweepAsync()
    {
        var database = (IMessageDatabase)theStore;
        // GH-6142: the sweep as the durability agent runs it on this provider
        await theHost.InvokeAsync(StaleInboxSweep.Build(database, theHost.GetRuntime().Options.Durability));
    }

    private async Task<Envelope> theInboxRowFor(Envelope envelope)
    {
        var incoming = await theStore.Admin.AllIncomingAsync();
        return incoming.Single(x => x.Id == envelope.Id);
    }

    [Fact]
    public async Task an_owned_incoming_row_older_than_the_stale_time_is_released()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = ClaimingNode;
        await theStore.Inbox.StoreIncomingAsync(envelope);

        await BackdateAsync(envelope, longerThanTheStaleTime);
        await runTheStaleSweepAsync();

        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(0);
    }

    [Fact]
    public async Task an_owned_incoming_row_inside_the_stale_time_is_left_alone()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = ClaimingNode;
        await theStore.Inbox.StoreIncomingAsync(envelope);

        await runTheStaleSweepAsync();

        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(ClaimingNode);
    }

    [Fact]
    public async Task recovery_reassignment_restarts_the_stale_clock()
    {
        // A row released to recovery long ago, then claimed by a node
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = TransportConstants.AnyNode;
        await theStore.Inbox.StoreIncomingAsync(envelope);
        await BackdateAsync(envelope, longerThanTheStaleTime);

        await theStore.ReassignIncomingAsync(ClaimingNode, [envelope]);
        await runTheStaleSweepAsync();

        // Before GH-5022 it kept its old timestamp, so the very next sweep released it again
        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(ClaimingNode);
    }

    /// <summary>
    /// Three parameters per envelope: on SQL Server (2,100 parameters a command) a reassignment of 700 or more
    /// envelopes in one command was refused, so a busy listener releasing its rows at shutdown released none
    /// </summary>
    [Fact]
    public async Task a_reassignment_of_more_rows_than_one_command_can_name()
    {
        var envelopes = new Envelope[1600];
        for (var i = 0; i < envelopes.Length; i++)
        {
            envelopes[i] = ObjectMother.Envelope();
            envelopes[i].Status = EnvelopeStatus.Incoming;

            // Owned by another node, not by any node: the host listens at these envelopes' destination, and its
            // inbox recovery would claim and run rows owned by any node while the test is reassigning them
            envelopes[i].OwnerId = ClaimingNode + 1;
        }

        await theStore.Inbox.StoreIncomingAsync(envelopes);

        await theStore.ReassignIncomingAsync(ClaimingNode, envelopes);

        var ids = envelopes.Select(x => x.Id).ToHashSet();
        var rows = (await theStore.Admin.AllIncomingAsync()).Where(x => ids.Contains(x.Id)).ToArray();
        rows.Length.ShouldBe(envelopes.Length);
        rows.Where(x => x.OwnerId != ClaimingNode).ShouldBeEmpty();
    }

    [Fact]
    public async Task promoting_a_due_scheduled_envelope_restarts_the_stale_clock()
    {
        await TestScheduledPoll.StopTheHostsScheduledJobPollingAsync(theHost);

        // A durable retry: the row was written long ago, and its retry is due now
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;
        // GH-6434: due to this test's poll only, never to the host's own scheduled job poll. See TestScheduledPoll
        var poll = new TestScheduledPoll();
        envelope.ScheduledTime = poll.Now().Subtract(1.Minutes());
        await theStore.Inbox.StoreIncomingAsync(envelope);
        await BackdateAsync(envelope, longerThanTheStaleTime);

        // A stand-in runtime, so the promoted envelope is not actually run
        var settings = poll.SettingsFor(theHost.GetRuntime().DurabilitySettings);
        await ((IMessageDatabase)theStore).PollForScheduledMessagesAsync(Substitute.For<IWolverineRuntime>(),
            NullLogger.Instance, settings, CancellationToken.None);

        var promoted = await theInboxRowFor(envelope);
        promoted.Status.ShouldBe(EnvelopeStatus.Incoming);
        promoted.OwnerId.ShouldBe(settings.AssignedNodeNumber);

        await runTheStaleSweepAsync();

        // Before GH-5022 the retry was released the moment it fired
        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(settings.AssignedNodeNumber);
    }

    [Fact]
    public async Task the_stale_sweep_leaves_scheduled_rows_alone()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = ClaimingNode;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.Add(1.Days());
        await theStore.Inbox.StoreIncomingAsync(envelope);
        await BackdateAsync(envelope, longerThanTheStaleTime);

        await runTheStaleSweepAsync();

        // Not waiting to run, so not stuck: the scheduled-job path owns it until it is due
        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(ClaimingNode);
    }

    private IMessageInboxHeartbeat theHeartbeat =>
        theStore.Inbox as IMessageInboxHeartbeat
        ?? throw new InvalidOperationException($"{theStore.GetType().Name} does not support the InboxStaleTime heartbeat");

    [Fact]
    public async Task the_heartbeat_restarts_the_clock_of_a_row_this_node_holds()
    {
        // A handler that has been running longer than the stale time
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = ClaimingNode;
        await theStore.Inbox.StoreIncomingAsync(envelope);
        await BackdateAsync(envelope, longerThanTheStaleTime);

        await theHeartbeat.RestartStaleClockAsync(ClaimingNode, [envelope]);
        await runTheStaleSweepAsync();

        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(ClaimingNode);
    }

    [Fact]
    public async Task the_heartbeat_does_not_keep_alive_a_row_another_node_owns()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = ClaimingNode + 1;
        await theStore.Inbox.StoreIncomingAsync(envelope);
        await BackdateAsync(envelope, longerThanTheStaleTime);

        // This node does not hold it, so its heartbeat must not keep it alive
        await theHeartbeat.RestartStaleClockAsync(ClaimingNode, [envelope]);
        await runTheStaleSweepAsync();

        (await theInboxRowFor(envelope)).OwnerId.ShouldBe(0);
    }

    /// <summary>
    /// A node that has fallen behind holds thousands of envelopes, and the heartbeat is handed every one of them.
    /// Their ids were chunked, but every chunk was appended to the same command, so the chunks' parameters added up.
    /// From 2,089 envelopes of one listener, SQL Server refused that command whole (2,100 parameters, two of them
    /// the driver's own), on every tick, and no clock was restarted at all: the sweep released rows the node still
    /// held, and another node ran them a second time. Each chunk is its own command now.
    /// </summary>
    [Fact]
    public async Task the_heartbeat_restarts_the_clock_of_more_rows_than_one_command_can_name()
    {
        // The host's own stale sweep would release the backdated rows before the heartbeat
        await TestScheduledPoll.StopTheHostsScheduledJobPollingAsync(theHost);

        var envelopes = new Envelope[2500];
        for (var i = 0; i < envelopes.Length; i++)
        {
            envelopes[i] = ObjectMother.Envelope();
            envelopes[i].Status = EnvelopeStatus.Incoming;
            envelopes[i].OwnerId = ClaimingNode;
        }

        await theStore.Inbox.StoreIncomingAsync(envelopes);

        // One in each chunk of ids, the first and the last envelope among them
        Envelope[] heldTooLong = [envelopes[0], envelopes[700], envelopes[1300], envelopes[1900], envelopes[^1]];
        foreach (var envelope in heldTooLong)
        {
            await BackdateAsync(envelope, longerThanTheStaleTime);
        }

        await theHeartbeat.RestartStaleClockAsync(ClaimingNode, envelopes);
        await runTheStaleSweepAsync();

        var incoming = await theStore.Admin.AllIncomingAsync();
        incoming.Count(x => x.OwnerId == ClaimingNode).ShouldBe(envelopes.Length);
    }

    /// <summary>
    /// GH-6823. The inbox <c>timestamp</c> column is written on the database's clock (its default and the stale-clock
    /// restarts), so the stale cutoff is computed on that clock too, in SQL. An application clock that disagrees with
    /// the database, by hours either way, no longer changes which rows count as stale. Row ages here are set on the
    /// database's clock (see <see cref="BackdateAsync" />)
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task a_skewed_application_clock_does_not_change_which_rows_are_stale(int skewHours)
    {
        var skewed = new ShiftableClock();
        skewed.Advance(skewHours.Hours());
        theHost.GetRuntime().Options.Durability.Clock = skewed;

        var staleTime = theHost.GetRuntime().Options.Durability.InboxStaleTime!.Value;

        var stale = ObjectMother.Envelope();
        stale.Status = EnvelopeStatus.Incoming;
        stale.OwnerId = ClaimingNode;
        await theStore.Inbox.StoreIncomingAsync(stale);
        await BackdateAsync(stale, longerThanTheStaleTime);

        var fresh = ObjectMother.Envelope();
        fresh.Status = EnvelopeStatus.Incoming;
        fresh.OwnerId = ClaimingNode;
        await theStore.Inbox.StoreIncomingAsync(fresh);
        // Well inside the stale time on the database's clock. A cutoff three hours ahead would release it too
        await BackdateAsync(fresh, staleTime / 4);

        await runTheStaleSweepAsync();

        // A cutoff three hours behind would have released neither
        (await theInboxRowFor(stale)).OwnerId.ShouldBe(0);
        (await theInboxRowFor(fresh)).OwnerId.ShouldBe(ClaimingNode);
    }

    /// <summary>
    /// GH-6823. No cutoff time leaves the application at all: the stale sweeps and the node record retention send
    /// the database an expression on its own clock, with no time parameter
    /// </summary>
    [Fact]
    public void the_stale_and_retention_cutoffs_are_computed_on_the_database_clock()
    {
        var database = (IMessageDatabase)theStore;
        var durability = theHost.GetRuntime().Options.Durability;

        var inboxCutoff = DatabaseClock.CutoffSql(database, durability.InboxStaleTime!.Value);
        inboxCutoff.ShouldNotBeNull();

        IDatabaseOperation[] operations =
        [
            new BumpStaleIncomingEnvelopesOperation(database, durability),
            new DeleteOldNodeEventRecords(database, durability)
        ];

        foreach (var operation in operations)
        {
            var builder = database.ToCommandBuilder();
            operation.ConfigureCommand(builder);
            var command = builder.Compile();

            command.Parameters.Count.ShouldBe(0, operation.Description);
        }

        var inboxBuilder = database.ToCommandBuilder();
        operations[0].ConfigureCommand(inboxBuilder);
        inboxBuilder.Compile().CommandText.ShouldContain(inboxCutoff);

        var retentionBuilder = database.ToCommandBuilder();
        operations[1].ConfigureCommand(retentionBuilder);
        retentionBuilder.Compile().CommandText
            .ShouldContain(DatabaseClock.CutoffSql(database, durability.NodeEventRecordExpirationTime)!);
    }
}
