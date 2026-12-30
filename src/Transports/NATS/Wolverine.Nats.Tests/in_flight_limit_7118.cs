using Shouldly;
using Wolverine.Configuration;
using Wolverine.Nats.Internal;
using Xunit;

namespace Wolverine.Nats.Tests;

/// <summary>
/// GH-7118. <c>MaxAckPending</c> is how many deliveries JetStream leaves unacknowledged, so a health snapshot can report
/// it as the listener's in flight limit.
/// </summary>
public class in_flight_limit_7118
{
    private static NatsEndpoint endpoint(bool jetStream, EndpointMode mode, int? maxAckPending = null)
    {
        return new NatsEndpoint("limits.7118", new NatsTransport(), EndpointRole.Application)
        {
            UseJetStream = jetStream, Mode = mode, MaxDegreeOfParallelism = 6, MaxAckPending = maxAckPending
        };
    }

    [Fact]
    public void a_native_ack_listener_reports_two_deliveries_per_lane()
    {
        endpoint(true, EndpointMode.NativeAck).InFlightLimit.ShouldBe(12);
    }

    [Fact]
    public void an_explicit_limit_is_reported_in_every_mode()
    {
        endpoint(true, EndpointMode.NativeAck, 40).InFlightLimit.ShouldBe(40);
        endpoint(true, EndpointMode.Inline, 40).InFlightLimit.ShouldBe(40);
    }

    [Fact]
    public void nothing_is_reported_without_a_known_limit()
    {
        endpoint(false, EndpointMode.BufferedInMemory).InFlightLimit.ShouldBeNull();
        endpoint(true, EndpointMode.Inline).InFlightLimit.ShouldBeNull();

        // -1 switches the limit off
        endpoint(true, EndpointMode.NativeAck, -1).InFlightLimit.ShouldBeNull();
    }
}
