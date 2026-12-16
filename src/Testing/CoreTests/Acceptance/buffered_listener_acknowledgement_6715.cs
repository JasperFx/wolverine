using Shouldly;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6715. When a listener acknowledges decides whether the Event Model reports it with AcknowledgesAfterHandling, not
// its mode: an inline or native-ack listener acknowledges once the handler is done, and a buffered one only when its
// transport settles each delivery after handling (Kafka's does). Either way the broker has to redeliver what is not
// acknowledged, and a durable listener is the inbox's business.
public class buffered_listener_acknowledgement_6715
{
    [Theory]
    [InlineData(EndpointMode.Inline, true, false, true)]
    [InlineData(EndpointMode.NativeAck, true, false, true)]
    [InlineData(EndpointMode.BufferedInMemory, true, true, true)]
    // A buffered listener that acknowledges on receipt: the broker would redeliver, but it has already forgotten the
    // message by the time it sits in the buffer
    [InlineData(EndpointMode.BufferedInMemory, true, false, false)]
    // Nothing redelivers: acknowledging late keeps nothing
    [InlineData(EndpointMode.BufferedInMemory, false, true, false)]
    [InlineData(EndpointMode.Inline, false, false, false)]
    // The inbox decides a durable listener
    [InlineData(EndpointMode.Durable, true, true, false)]
    public void a_listener_acknowledges_after_handling_by_when_it_settles(EndpointMode mode, bool redelivers,
        bool bufferedSettlesAfterHandling, bool expected)
    {
        var endpoint = new AcknowledgingEndpoint(redelivers, bufferedSettlesAfterHandling) { Mode = mode };

        EventModelDelivery.AcknowledgesAfterHandling(endpoint).ShouldBe(expected);
    }

    [Fact]
    public void a_local_queue_never_acknowledges_after_handling()
    {
        var queue = new LocalQueue("six-seven-one-five") { Mode = EndpointMode.BufferedInMemory };

        queue.BufferedListenerSettlesAfterHandling.ShouldBeFalse();
        EventModelDelivery.AcknowledgesAfterHandling(queue).ShouldBeFalse();
    }

    [Fact]
    public void no_endpoint_settles_a_buffered_listener_after_handling_by_default()
    {
        new AcknowledgingEndpoint(true, false).BufferedListenerSettlesAfterHandling.ShouldBeFalse();
    }

    private class AcknowledgingEndpoint : Endpoint
    {
        private readonly bool _redelivers;
        private readonly bool _bufferedSettlesAfterHandling;

        public AcknowledgingEndpoint(bool redelivers, bool bufferedSettlesAfterHandling)
            : base(new Uri("acking://queue/carts"), EndpointRole.Application)
        {
            _redelivers = redelivers;
            _bufferedSettlesAfterHandling = bufferedSettlesAfterHandling;
        }

        internal override bool RedeliversUnacknowledged => _redelivers;

        internal override bool BufferedListenerSettlesAfterHandling => _bufferedSettlesAfterHandling;

        protected override bool supportsNativeAck => true;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
            => throw new NotSupportedException();

        protected override ISender CreateSender(IWolverineRuntime runtime) => throw new NotSupportedException();
    }
}
