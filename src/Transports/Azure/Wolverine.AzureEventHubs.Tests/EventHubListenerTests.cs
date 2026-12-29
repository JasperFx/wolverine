using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Bobcat;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

/// <summary>
/// A listener that is never started, driven the way its processor would drive it
/// </summary>
public class EventHubListenerTests : IAsyncLifetime
{
    private const string ConnectionString =
        "Endpoint=sb://wolverine.servicebus.windows.net/;SharedAccessKeyName=name;SharedAccessKey=key=";

    private readonly AzureEventHubsTransport theTransport = new()
    {
        ConnectionString = ConnectionString,
        CheckpointStore = Substitute.For<CheckpointStore>()
    };

    private readonly IReceiver theReceiver = Substitute.For<IReceiver>();
    private readonly EventHubListener theListener;
    private int _received;

    public EventHubListenerTests()
    {
        var hub = theTransport.Hubs["orders"];

        // A receiver that never accepts what it is given
        theReceiver.ReceivedAsync(Arg.Any<IListener>(), Arg.Any<Envelope>()).Returns(call =>
        {
            Interlocked.Increment(ref _received);
            return call.Arg<IListener>().DeferAsync(call.Arg<Envelope>());
        });

        theListener = new EventHubListener(hub, Substitute.For<IEventHubEnvelopeMapper>(), theReceiver,
            NullLogger.Instance, 1.Seconds());
    }

    private IEventHubProcessorHandler theHandler => theListener;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await theListener.DisposeAsync();
        await theTransport.DisposeAsync();
    }

    private async Task receiveOneAsync()
    {
        await theHandler.PartitionAssignedAsync("0", TestContext.Current.CancellationToken);
        await theHandler.ProcessAsync(
            [EventHubsModelFactory.EventData(new BinaryData("x"), sequenceNumber: 1, offsetString: "o1")], "0",
            TestContext.Current.CancellationToken);
        Volatile.Read(ref _received).ShouldBe(1);
    }

    private async Task waitForAsync(int received)
    {
        for (var i = 0; i < 500 && Volatile.Read(ref _received) < received; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task a_deferred_event_is_handed_over_again_after_a_pause()
    {
        await receiveOneAsync();

        await waitForAsync(2);
        Volatile.Read(ref _received).ShouldBeGreaterThanOrEqualTo(2);
    }

    // Its next owner reads the event again, so this copy would be a repeat that keeps repeating
    [Fact]
    public async Task a_deferred_event_is_dropped_once_its_partition_is_lost()
    {
        await receiveOneAsync();

        theHandler.PartitionLost("0", ProcessingStoppedReason.OwnershipLost);

        (await SpecAssert.ContinuallyAsync("_received", () => Volatile.Read(ref _received), 1,
                EventHubListener.DeferralDelay + 500.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("_received stays 1 for EventHubListener.DeferralDelay + 500.Milliseconds()");
    }

    // The same partition, but another assignment of it
    [Fact]
    public async Task a_deferred_event_is_dropped_when_its_partition_was_lost_and_came_back()
    {
        await receiveOneAsync();

        theHandler.PartitionLost("0", ProcessingStoppedReason.OwnershipLost);
        await theHandler.PartitionAssignedAsync("0", TestContext.Current.CancellationToken);

        (await SpecAssert.ContinuallyAsync("_received", () => Volatile.Read(ref _received), 1,
                EventHubListener.DeferralDelay + 500.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("_received stays 1 for EventHubListener.DeferralDelay + 500.Milliseconds()");
    }
}
