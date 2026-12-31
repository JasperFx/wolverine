using JasperFx.Core;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

public interface IOtherStore7136;

/// <summary>
/// GH-7135 and GH-7136. While one tenant's database or an ancillary store is down, the listener keeps running for the
/// others, and a message for the store that is down waits a little before it goes back to the broker. Before, it went
/// round between the broker and the listener as fast as the store refused it (GH-7135), and an ancillary store's failure
/// paused the whole listener, which a probe of the main store started again every two seconds (GH-7136). Only a limited
/// number wait at once: a waiting message is unacknowledged and holds a place of the broker's prefetch.
/// </summary>
public class store_outage_waits_before_hand_back_7135_7136
{
    private readonly FakeTimeProvider theClock = new();
    private readonly IListener theListener = Substitute.For<IListener>();
    private readonly IHandlerPipeline thePipeline = Substitute.For<IHandlerPipeline>();
    private readonly MockWolverineRuntime theRuntime = new();
    private DurableReceiver theReceiver = null!;

    public store_outage_waits_before_hand_back_7135_7136()
    {
        theRuntime.DurabilitySettings.Clock = theClock;
        theRuntime.DurabilitySettings.StoreOutageRedeliveryDelay = 1.Seconds();

        // The batch write fails for its tenant too, as MultiTenantedMessageStore fails, and the envelopes are tried one at
        // a time next
        theRuntime.Storage.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>())
            .Throws(x => new TenantedInboxWriteException(x.Arg<IReadOnlyList<Envelope>>(), false,
                [new TimeoutException("tenant database is down")]));
    }

    private void buildReceiver()
    {
        theReceiver = new DurableReceiver(new StubEndpoint("one", new StubTransport()) { MaxDegreeOfParallelism = 10 },
            theRuntime, thePipeline);
    }

    private Envelope failsForItsTenant()
    {
        var envelope = ObjectMother.Envelope();
        envelope.TenantId = "downed";

        theRuntime.Storage.Inbox.StoreIncomingAsync(envelope)
            .Throws(new TenantedInboxWriteException([envelope], false, [new TimeoutException("tenant database is down")]));

        return envelope;
    }

    private async Task receiveAsync(params Envelope[] envelopes)
    {
        foreach (var envelope in envelopes)
        {
            await theReceiver.ProcessReceivedMessagesAsync(DateTimeOffset.UtcNow, theListener, [envelope]);
        }
    }

    private int defers => theListener.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(IListener.DeferAsync));

    private static async Task waitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            watch.Elapsed.ShouldBeLessThan(10.Seconds());
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task a_message_for_a_tenant_database_that_is_down_waits_before_it_goes_back()
    {
        buildReceiver();
        var envelope = failsForItsTenant();

        await receiveAsync(envelope);
        await waitFor(() => theReceiver.WaitingForStoreOutage == 1);

        // Before GH-7135 it went back to the broker at once
        await theListener.DidNotReceive().DeferAsync(envelope);
        theReceiver.InboxUnavailableSignaled.ShouldBeFalse();

        theClock.Advance(1.Seconds());
        await waitFor(() => theReceiver.WaitingForStoreOutage == 0);
        await theListener.Received().DeferAsync(envelope);
    }

    [Fact]
    public async Task only_a_limited_number_wait_and_the_rest_go_back_at_once()
    {
        theRuntime.DurabilitySettings.StoreOutageWaitingLimit = 2;
        buildReceiver();

        await receiveAsync(Enumerable.Range(0, 5).Select(_ => failsForItsTenant()).ToArray());

        await waitFor(() => defers == 3);
        theReceiver.WaitingForStoreOutage.ShouldBe(2);
    }

    [Fact]
    public async Task by_default_half_the_parallelism_waits()
    {
        buildReceiver();

        await receiveAsync(Enumerable.Range(0, 8).Select(_ => failsForItsTenant()).ToArray());

        await waitFor(() => defers == 3);
        theReceiver.WaitingForStoreOutage.ShouldBe(5);
    }

    [Fact]
    public async Task a_delay_of_zero_sends_it_back_at_once_as_before()
    {
        theRuntime.DurabilitySettings.StoreOutageRedeliveryDelay = TimeSpan.Zero;
        buildReceiver();

        await receiveAsync(failsForItsTenant());

        await waitFor(() => defers == 1);
        theReceiver.WaitingForStoreOutage.ShouldBe(0);
    }

    [Fact]
    public async Task a_drain_sends_the_waiting_messages_back_at_once()
    {
        buildReceiver();
        var envelope = failsForItsTenant();

        await receiveAsync(envelope);
        await waitFor(() => theReceiver.WaitingForStoreOutage == 1);

        await theReceiver.DrainAsync();

        theReceiver.WaitingForStoreOutage.ShouldBe(0);
        await theListener.Received().DeferAsync(envelope);
    }

    [Fact]
    public async Task an_ancillary_store_that_is_down_does_not_pause_the_listener()
    {
        var ancillary = Substitute.For<IMessageStore>();
        ancillary.Name.Returns("other");
        ancillary.Uri.Returns(new Uri("wolverinedb://other"));

        var stores = new MessageStoreCollection(theRuntime, [],
            [new AncillaryMessageStore(typeof(IOtherStore7136), ancillary)]);
        theRuntime.StoresOverride = stores;

        var envelope = ObjectMother.Envelope();
        stores.MapMessageTypeToAncillaryStore(envelope.MessageType!, typeof(IOtherStore7136));
        ancillary.Inbox.StoreIncomingAsync(Arg.Any<Envelope>()).Throws(new TimeoutException("the other database is down"));
        ancillary.Inbox.StoreIncomingAsync(Arg.Any<IReadOnlyList<Envelope>>())
            .Throws(new TimeoutException("the other database is down"));

        buildReceiver();
        await receiveAsync(envelope);
        await waitFor(() => theReceiver.WaitingForStoreOutage == 1);

        // Before GH-7136 this paused the listener, and the probe of the main store started it again two seconds later
        theReceiver.InboxUnavailableSignaled.ShouldBeFalse();
        await theListener.DidNotReceive().DeferAsync(envelope);

        theClock.Advance(1.Seconds());
        await waitFor(() => theReceiver.WaitingForStoreOutage == 0);
        await theListener.Received().DeferAsync(envelope);
    }

    [Fact]
    public async Task a_main_store_failure_still_pauses_the_listener()
    {
        buildReceiver();
        var envelope = ObjectMother.Envelope();
        theRuntime.Storage.Inbox.StoreIncomingAsync(envelope).Throws(new TimeoutException("the main database is down"));

        await receiveAsync(envelope);
        await waitFor(() => theReceiver.InboxUnavailableSignaled);

        theReceiver.WaitingForStoreOutage.ShouldBe(0);
    }
}
