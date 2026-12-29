using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Bugs;

/// <summary>
/// GH-6996. When a node dies with rows in its outbox, another node recovers them through its own sending agent for the
/// destination. A destination this node uses inline (<c>ProcessInline()</c>, or <c>ProcessInParallelWithNativeAcks()</c>
/// on a listener of the same queue) or buffered has no outbox behind its agent: the recovery handed the envelope over,
/// deleted the row at once, and a send the broker refused was retried in memory and then dropped. Now a recovered row is
/// deleted only once the destination has taken it, and a row it would not take is released for a later pass
/// </summary>
public class Bug_6996_outbox_recovery_through_a_non_durable_agent : IAsyncLifetime
{
    private const int PageSize = 10;

    private IHost _host = null!;
    private GatedEndpoint theInline = null!;
    private GatedEndpoint theBuffered = null!;

    // Stands in for a message store's outbox: the rows, and the node that owns each one
    private readonly Dictionary<Guid, (Envelope Envelope, int Owner)> theRows = new();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly IMessageOutbox theOutbox = Substitute.For<IMessageOutbox>();
    private int thePagesLoaded;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.RecoveryBatchSize = PageSize;

                var transport = opts.Transports.GetOrCreate<GatedTransport>();

                // NativeAck sends through the same inline agent as Inline
                theInline = transport.Endpoints["inline-6996"];
                theInline.Mode = EndpointMode.Inline;

                theBuffered = transport.Endpoints["buffered-6996"];
                theBuffered.Mode = EndpointMode.BufferedInMemory;
            }).StartAsync();

        theStore.Outbox.Returns(theOutbox);

        theOutbox.LoadOutgoingAsync(Arg.Any<Uri>()).Returns(call =>
        {
            var destination = call.Arg<Uri>();
            lock (theRows)
            {
                thePagesLoaded++;
                return (IReadOnlyList<Envelope>)theRows.Values
                    .Where(x => x.Owner == TransportConstants.AnyNode && x.Envelope.Destination == destination)
                    .Select(x => x.Envelope).Take(PageSize).ToList();
            }
        });

        theOutbox.DiscardAndReassignOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<Envelope[]>(), Arg.Any<int>())
            .Returns(call =>
            {
                lock (theRows)
                {
                    foreach (var discarded in call.ArgAt<Envelope[]>(0)) theRows.Remove(discarded.Id);
                    foreach (var reassigned in call.ArgAt<Envelope[]>(1))
                    {
                        if (theRows.TryGetValue(reassigned.Id, out var row))
                        {
                            theRows[reassigned.Id] = (row.Envelope, call.ArgAt<int>(2));
                        }
                    }
                }

                return Task.CompletedTask;
            });

        theOutbox.DeleteOutgoingAsync(Arg.Any<Envelope>()).Returns(call =>
        {
            lock (theRows) theRows.Remove(call.Arg<Envelope>().Id);
            return Task.CompletedTask;
        });

        theOutbox.DeleteOutgoingAsync(Arg.Any<Envelope[]>()).Returns(call =>
        {
            lock (theRows)
            {
                foreach (var envelope in call.Arg<Envelope[]>()) theRows.Remove(envelope.Id);
            }

            return Task.CompletedTask;
        });
    }

    public async ValueTask DisposeAsync()
    {
        theInline.Unavailable = false;
        theBuffered.Unavailable = false;

        await _host.StopAsync();
        _host.Dispose();
    }

    private GatedEndpoint endpointFor(EndpointMode mode) =>
        mode == EndpointMode.Inline ? theInline : theBuffered;

    // Rows a dead node left in the outbox, once the orphan sweep has released them to any node
    private Envelope[] storeOrphanedRows(GatedEndpoint destination, int count)
    {
        var runtime = _host.GetRuntime();
        var envelopes = new Envelope[count];
        lock (theRows)
        {
            for (var i = 0; i < count; i++)
            {
                var envelope = new Envelope(new Bug6996Message(i))
                {
                    Id = Guid.NewGuid(),
                    Destination = destination.Uri,
                    Serializer = runtime.Options.DefaultSerializer,
                    ContentType = runtime.Options.DefaultSerializer!.ContentType,
                    Status = EnvelopeStatus.Outgoing,
                    OwnerId = TransportConstants.AnyNode
                };

                envelopes[i] = envelope;
                theRows[envelope.Id] = (envelope, TransportConstants.AnyNode);
            }
        }

        return envelopes;
    }

    private async Task recoverOnePageAsync(GatedEndpoint destination)
    {
        var runtime = _host.GetRuntime();
        var agent = DestinationRecovery.SendingAgentForRecovery(runtime, destination.Uri);
        agent.IsDurable.ShouldBeFalse("Precondition: the application configured this destination non-durable");

        await DestinationRecovery.RecoverOutgoingAsync(theStore, agent, runtime.DurabilitySettings.AssignedNodeNumber,
            NullLogger.Instance, null, CancellationToken.None, runtime);
    }

    private (int Owner, bool Exists) rowOf(Envelope envelope)
    {
        lock (theRows)
        {
            return theRows.TryGetValue(envelope.Id, out var row) ? (row.Owner, true) : (0, false);
        }
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public async Task a_recovered_row_is_not_lost_while_the_destination_refuses_it(EndpointMode mode)
    {
        var destination = endpointFor(mode);
        var rows = storeOrphanedRows(destination, 3);

        destination.Unavailable = true;
        await recoverOnePageAsync(destination);

        // Long enough for the sending agent's in-memory retries to give up on anything it was handed
        (await SpecAssert.ContinuallyAsync(() => destination.Sent.IsEmpty, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("destination.Sent stays empty for 1.Seconds()");
        foreach (var row in rows)
        {
            var (owner, exists) = rowOf(row);
            exists.ShouldBeTrue($"The outbox row of {row.Id} was deleted although the destination never took it");
            owner.ShouldBe(TransportConstants.AnyNode, "The row is released for a later recovery pass on any node");
        }

        // The destination takes messages again: a later pass sends each one exactly once and retires its row
        destination.Unavailable = false;
        await recoverOnePageAsync(destination);
        await recoverOnePageAsync(destination);

        destination.Sent.OrderBy(x => x).ShouldBe(rows.Select(x => x.Id).OrderBy(x => x));
        lock (theRows) theRows.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public async Task a_refused_send_ends_the_pass(EndpointMode mode)
    {
        // What bounds re-recovery: a pass that cannot send claims no second page, so a destination that refuses
        // everything costs one failed send per recovery poll, not a hot loop over the same released rows
        var destination = endpointFor(mode);
        var rows = storeOrphanedRows(destination, PageSize * 2 + 5);

        destination.Unavailable = true;

        var runtime = _host.GetRuntime();
        var agent = DestinationRecovery.SendingAgentForRecovery(runtime, destination.Uri);
        await new RecoverOutgoingMessagesCommand(agent, theStore, NullLogger.Instance)
            .ExecuteAsync(runtime, CancellationToken.None);
        await runtime.RecoveryLanes.WaitForIdleAsync().WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        thePagesLoaded.ShouldBe(1);
        destination.Sent.ShouldBeEmpty();
        foreach (var row in rows)
        {
            rowOf(row).ShouldBe((TransportConstants.AnyNode, true));
        }
    }

    [Fact]
    public async Task a_destination_that_takes_messages_gets_every_page_in_one_pass()
    {
        var rows = storeOrphanedRows(theInline, PageSize * 2 + 5);

        var runtime = _host.GetRuntime();
        var agent = DestinationRecovery.SendingAgentForRecovery(runtime, theInline.Uri);
        await new RecoverOutgoingMessagesCommand(agent, theStore, NullLogger.Instance)
            .ExecuteAsync(runtime, CancellationToken.None);
        await runtime.RecoveryLanes.WaitForIdleAsync().WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        theInline.Sent.OrderBy(x => x).ShouldBe(rows.Select(x => x.Id).OrderBy(x => x));
        lock (theRows) theRows.ShouldBeEmpty();
    }
}

public record Bug6996Message(int Number);
