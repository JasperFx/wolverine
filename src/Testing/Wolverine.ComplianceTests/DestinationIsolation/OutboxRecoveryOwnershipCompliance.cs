using System.Diagnostics;
using Bobcat;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests.DestinationIsolation;

/// <summary>
/// GH-6204. The outbox recovery only ever takes the rows no node owns. A row a live node owns is that node's to send:
/// its durable sending agent may be holding it while the broker is down, or sending it right now, and a second node
/// recovering it as well sends the message twice. Two nodes recovering the same destination at once must not both send
/// a row either: the claim is conditional on the row still being unowned, and the recovery sends only what it reads
/// back as its own. A store's suite subclasses this and supplies its persistence. Neither the durability agent nor the
/// scheduled message poller runs here; every recovery step is driven by the test
/// </summary>
public abstract class OutboxRecoveryOwnershipCompliance : IAsyncLifetime
{
    public const string DestinationName = "outbox-recovery-6204";

    /// <summary>Stands in for another node that is alive and owns rows in the outbox</summary>
    public const int OtherLiveNode = 999_998;

    private static readonly TimeSpan FailureBound = 15.Seconds();

    protected IHost theHost = null!;
    protected GatedEndpoint theDestination = null!;

    /// <summary>GH-6996. A destination this node sends to inline, as a NativeAck or Inline listener of the same queue does</summary>
    protected GatedEndpoint theInlineDestination = null!;

    /// <summary>GH-6996. A destination this node sends to buffered in memory</summary>
    protected GatedEndpoint theBufferedDestination = null!;

    protected static Uri DestinationUri => GatedTransport.ToUri(DestinationName);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Wire this provider's message persistence into the options</summary>
    protected abstract void configureStorage(WolverineOptions opts);

    /// <summary>
    /// Start every scenario from empty storage. The default resets Wolverine's own resources
    /// </summary>
    protected virtual Task resetStateAsync(IHost host)
    {
        return host.ResetResourceState();
    }

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "OutboxRecoveryOwnership";
                opts.Discovery.DisableConventionalDiscovery();

                configureStorage(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Only the recovery steps a test drives may run
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                var transport = opts.Transports.GetOrCreate<GatedTransport>();
                theDestination = transport.Endpoints[DestinationName];
                theDestination.Mode = EndpointMode.Durable;

                theInlineDestination = transport.Endpoints[DestinationName + "-inline"];
                theInlineDestination.Mode = EndpointMode.Inline;

                theBufferedDestination = transport.Endpoints[DestinationName + "-buffered"];
                theBufferedDestination.Mode = EndpointMode.BufferedInMemory;

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await resetStateAsync(theHost);
    }

    public virtual async ValueTask DisposeAsync()
    {
        theDestination.SendGate.Open();
        theInlineDestination.Unavailable = false;
        theBufferedDestination.Unavailable = false;

        await theHost.StopAsync();
        theHost.Dispose();
    }

    protected IMessageStore theStore => theHost.GetRuntime().Storage;

    protected int thisNode => theHost.GetRuntime().DurabilitySettings.AssignedNodeNumber;

    /// <summary>
    /// An outbox row for the destination written straight to the store, owned by <paramref name="ownerId"/>
    /// </summary>
    protected async Task<Envelope> storeOutboxRowAsync(int ownerId, Uri? destination = null)
    {
        var message = new RecoveredOutboxMessage(Guid.NewGuid());
        var envelope = new Envelope(message)
        {
            Id = Guid.NewGuid(),
            Destination = destination ?? DestinationUri,
            Status = EnvelopeStatus.Outgoing,
            OwnerId = ownerId,
            MessageType = message.GetType().ToMessageTypeName(),
            ContentType = "application/json",
            Data = "{}"u8.ToArray(),
            SentAt = DateTimeOffset.UtcNow
        };

        await theStore.Outbox.StoreOutgoingAsync(envelope, ownerId);
        return envelope;
    }

    private async Task<Envelope?> outboxRowAsync(Guid id)
    {
        var rows = await theStore.Admin.AllOutgoingAsync();
        return rows.SingleOrDefault(x => x.Id == id);
    }

    [Fact]
    public async Task the_recovery_reads_only_the_rows_no_node_owns()
    {
        var unowned = await storeOutboxRowAsync(TransportConstants.AnyNode);
        var owned = await storeOutboxRowAsync(OtherLiveNode);

        var page = await theStore.Outbox.LoadOutgoingAsync(DestinationUri);

        page.Select(x => x.Id).ShouldBe([unowned.Id]);
        page.ShouldNotContain(x => x.Id == owned.Id);
    }

    [Fact]
    public async Task the_recovery_never_sends_a_row_another_live_node_owns()
    {
        var unowned = await storeOutboxRowAsync(TransportConstants.AnyNode);
        var owned = await storeOutboxRowAsync(OtherLiveNode);

        var runtime = theHost.GetRuntime();
        var sendingAgent = DestinationRecovery.SendingAgentForRecovery(runtime, DestinationUri);
        await DestinationRecovery.RecoverOutgoingAsync(theStore, sendingAgent, thisNode, NullLogger.Instance, null,
            Token);

        // The unowned row is recovered and sent...
        await waitUntilSentAsync(unowned.Id);

        // ...and the row the other node owns is still that node's alone, never sent from here
        theDestination.Sent.ShouldNotContain(owned.Id);
        var row = await outboxRowAsync(owned.Id);
        row.ShouldNotBeNull();
        row.OwnerId.ShouldBe(OtherLiveNode);
    }

    [Fact]
    public async Task two_nodes_recovering_at_once_claim_a_row_only_once()
    {
        const int firstNode = 101;
        const int secondNode = 102;

        var row = await storeOutboxRowAsync(TransportConstants.AnyNode);
        var outbox = theStore.Outbox;

        // Both nodes read the same page of unowned rows
        var readByFirst = (await outbox.LoadOutgoingAsync(DestinationUri)).ToArray();
        var readBySecond = (await outbox.LoadOutgoingAsync(DestinationUri)).ToArray();
        readByFirst.Select(x => x.Id).ShouldBe([row.Id]);
        readBySecond.Select(x => x.Id).ShouldBe([row.Id]);

        // The first claims the row, reads its claim back and is about to send it...
        await outbox.DiscardAndReassignOutgoingAsync([], readByFirst, firstNode);
        var claimedByFirst = await readBack(readByFirst, firstNode);
        claimedByFirst.Select(x => x.Id).ShouldBe([row.Id]);

        // ...when the second claims the page it read. It must not take the row from the first, or both send it
        await outbox.DiscardAndReassignOutgoingAsync([], readBySecond, secondNode);
        var claimedBySecond = await readBack(readBySecond, secondNode);
        claimedBySecond.ShouldBeEmpty();

        (await outboxRowAsync(row.Id))!.OwnerId.ShouldBe(firstNode);
    }

    [Fact]
    public async Task releasing_rows_back_to_any_node_takes_them_from_their_owner()
    {
        // A sending agent letting go of what it holds, or a recovery that stopped part way, hands its rows back to any
        // node. That reassignment is not conditional on the row being unowned
        var owned = await storeOutboxRowAsync(thisNode);

        await theStore.Outbox.DiscardAndReassignOutgoingAsync([], [owned], TransportConstants.AnyNode);

        (await outboxRowAsync(owned.Id))!.OwnerId.ShouldBe(TransportConstants.AnyNode);
    }

    /// <summary>
    /// GH-6996. A dead node's rows, once released to any node, recovered here through a sending agent with no outbox
    /// behind it. While the destination refuses them they stay in the outbox for a later pass; once it takes messages
    /// again each one is sent exactly once and its row is retired
    /// </summary>
    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public async Task a_row_recovered_through_a_non_durable_agent_is_not_lost_when_the_send_fails(EndpointMode mode)
    {
        var destination = mode == EndpointMode.Inline ? theInlineDestination : theBufferedDestination;

        var rows = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            rows.Add(await storeOutboxRowAsync(TransportConstants.AnyNode, destination.Uri));
        }

        var runtime = theHost.GetRuntime();
        var sendingAgent = DestinationRecovery.SendingAgentForRecovery(runtime, destination.Uri);
        sendingAgent.IsDurable.ShouldBeFalse("Precondition: the application configured this destination non-durable");

        destination.Unavailable = true;
        await DestinationRecovery.RecoverOutgoingAsync(theStore, sendingAgent, thisNode, NullLogger.Instance, null,
            Token, runtime);

        // Long enough for the sending agent's in-memory retries to give up on anything it was handed
        (await SpecAssert.ContinuallyAsync(() => destination.Sent.IsEmpty, 1.Seconds(), cancellation: Token))
            .ShouldBeTrue("destination.Sent stays empty for 1.Seconds()");
        foreach (var row in rows)
        {
            var stored = await outboxRowAsync(row.Id);
            stored.ShouldNotBeNull($"The outbox row of {row.Id} was deleted although the destination never took it");
            stored.OwnerId.ShouldBe(TransportConstants.AnyNode);
        }

        destination.Unavailable = false;
        await DestinationRecovery.RecoverOutgoingAsync(theStore, sendingAgent, thisNode, NullLogger.Instance, null,
            Token, runtime);
        await DestinationRecovery.RecoverOutgoingAsync(theStore, sendingAgent, thisNode, NullLogger.Instance, null,
            Token, runtime);

        destination.Sent.OrderBy(x => x).ShouldBe(rows.Select(x => x.Id).OrderBy(x => x));

        var left = await theStore.Admin.AllOutgoingAsync();
        left.ShouldNotContain(x => rows.Any(r => r.Id == x.Id));
    }

    /// <summary>
    /// What the recovery sends after its claim: the rows it reads back as its own where the store can tell, which is
    /// every store that changes unowned outbox rows (<see cref="IOutboxScheduledMessages"/>)
    /// </summary>
    private async Task<IReadOnlyList<Envelope>> readBack(Envelope[] claimed, int node)
    {
        theStore.Outbox.ShouldBeAssignableTo<IOutboxScheduledMessages>(
            "the recovery reads back what it claimed only from a store that implements IOutboxScheduledMessages");

        return await ((IOutboxScheduledMessages)theStore.Outbox).LoadClaimedOutgoingAsync(claimed, node);
    }

    private async Task waitUntilSentAsync(Guid envelopeId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!theDestination.Sent.Contains(envelopeId))
        {
            if (stopwatch.Elapsed > FailureBound)
            {
                throw new TimeoutException($"Envelope {envelopeId} was never sent");
            }

            await Task.Delay(25, Token);
        }
    }
}

public record RecoveredOutboxMessage(Guid Id);
