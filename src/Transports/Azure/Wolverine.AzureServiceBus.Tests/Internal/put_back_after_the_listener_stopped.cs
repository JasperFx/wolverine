using Azure.Messaging.ServiceBus;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests.Internal;

/// <summary>
/// What a stopped listener does with a message that comes back to it. It sends a copy only where nobody else has the
/// message: buffered, and completed on receipt
/// </summary>
public class put_back_after_the_listener_stopped
{
    private readonly ISender theRequeueSender = Substitute.For<ISender>();

    private async Task<int> copiesSentAsync(EndpointMode mode, bool completed, bool stopped = true,
        bool reachesOthers = false)
    {
        var queue = new AzureServiceBusTransport().Queues["stopped"];
        queue.Mode = mode;

        await using var listener = new BatchedAzureServiceBusListener(queue, NullLogger.Instance,
            Substitute.For<IReceiver>(), Substitute.For<ServiceBusReceiver>(),
            Substitute.For<IAzureServiceBusEnvelopeMapper>(), theRequeueSender, 3)
        {
            RequeueReachesOtherSubscriptions = reachesOthers
        };

        if (stopped) await listener.StopAsync();

        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: Guid.NewGuid().ToString(),
            lockTokenGuid: Guid.NewGuid());
        await listener.DeferAsync(new AzureServiceBusEnvelope(message, Substitute.For<ServiceBusReceiver>())
        {
            Id = Guid.NewGuid(), IsCompleted = completed
        });

        return theRequeueSender.ReceivedCalls().Count(x => x.GetMethodInfo().Name == nameof(ISender.SendAsync));
    }

    [Fact]
    public async Task a_buffered_message_goes_back_as_a_copy()
    {
        (await copiesSentAsync(EndpointMode.BufferedInMemory, true)).ShouldBe(1);
    }

    [Fact]
    public async Task no_copy_when_azure_service_bus_still_has_the_message()
    {
        (await copiesSentAsync(EndpointMode.BufferedInMemory, false)).ShouldBe(0);
        (await copiesSentAsync(EndpointMode.NativeAck, false)).ShouldBe(0);
    }

    [Fact]
    public async Task no_copy_of_a_message_in_the_inbox()
    {
        (await copiesSentAsync(EndpointMode.Durable, true)).ShouldBe(0);
    }

    [Fact]
    public async Task no_copy_to_a_topic_with_other_subscriptions()
    {
        (await copiesSentAsync(EndpointMode.BufferedInMemory, true, reachesOthers: true)).ShouldBe(0);
    }

    [Theory]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Durable)]
    public async Task a_running_listener_requeues_as_before(EndpointMode mode)
    {
        (await copiesSentAsync(mode, false, stopped: false, reachesOthers: true)).ShouldBe(1);
    }
}
