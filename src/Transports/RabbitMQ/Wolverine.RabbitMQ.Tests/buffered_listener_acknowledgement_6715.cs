using Wolverine.RabbitMQ.Internal;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

// GH-6715. RabbitMQ requeues what a closed channel left unacknowledged, so an inline listener acknowledges after
// handling. A buffered listener acknowledges each delivery as soon as it is queued in memory (BufferedReceiver posts
// the CompleteAsync that sends basic.ack on receipt), so a crash loses what is still in the buffer: the Event Model
// never reports it with AcknowledgesAfterHandling.
public class buffered_listener_acknowledgement_6715
{
    [Theory]
    [InlineData(EndpointMode.Inline, true)]
    [InlineData(EndpointMode.BufferedInMemory, false)]
    public void only_a_listener_that_acknowledges_after_handling_reports_it(EndpointMode mode, bool expected)
    {
        var endpoint = new RabbitMqQueue("carts", new RabbitMqTransport());
        endpoint.Mode = mode;

        // The broker would deliver an unacknowledged message again; it is the buffered listener that lets go early
        endpoint.RedeliversUnacknowledged.ShouldBeTrue();
        endpoint.BufferedListenerSettlesAfterHandling.ShouldBeFalse();
        EventModelDelivery.AcknowledgesAfterHandling(endpoint).ShouldBe(expected);
    }
}
