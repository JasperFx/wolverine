using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

/// <summary>
/// GH-7102. When a slot listener's deliveries are left with the broker during an inbox outage, and when they are deferred
/// </summary>
public class slot_listener_outage_7102
{
    private static IListener listenerThatKeepsDeliveries()
    {
        var listener = Substitute.For<IListener, ISupportDelayedRequeue>();
        listener.Address.Returns(new Uri("stub://slot1"));
        return listener;
    }

    [Fact]
    public void deliveries_are_kept_while_the_pause_is_under_way_and_forgotten_once_the_listener_stopped()
    {
        var outage = new SlotListenerOutage(listenerThatKeepsDeliveries(), null);

        outage.TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeTrue();
        outage.Finish(stopped: true).ShouldBeEmpty();

        // One that arrives late is back at the broker too
        outage.TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeTrue();
    }

    [Fact]
    public void they_are_handed_back_in_order_when_the_listener_did_not_stop()
    {
        var outage = new SlotListenerOutage(listenerThatKeepsDeliveries(), null);
        var envelopes = new[] { ObjectMother.Envelope(), ObjectMother.Envelope(), ObjectMother.Envelope() };
        foreach (var envelope in envelopes) outage.TryLeaveUnsettled(envelope).ShouldBeTrue();

        outage.Finish(stopped: false).ShouldBe(envelopes);
        outage.TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeFalse();
    }

    [Fact]
    public void a_listener_without_the_marker_defers()
    {
        var listener = Substitute.For<IListener>();
        listener.Address.Returns(new Uri("stub://slot1"));

        new SlotListenerOutage(listener, null).TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeFalse();
    }

    // A quorum queue drops a message after 20 returns, and a store can answer the probe while it refuses every write
    [Fact]
    public void pauses_without_a_stored_message_in_between_stop_returning_deliveries_in_place()
    {
        SlotListenerOutage? previous = null;
        for (var i = 1; i <= SlotListenerOutage.MaximumInARow; i++)
        {
            previous = new SlotListenerOutage(listenerThatKeepsDeliveries(), previous);
            previous.InARow.ShouldBe(i);
            previous.TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeTrue();
        }

        var next = new SlotListenerOutage(listenerThatKeepsDeliveries(), previous);
        next.TryLeaveUnsettled(ObjectMother.Envelope()).ShouldBeFalse();

        next.InboxAnsweredSince = true;
        new SlotListenerOutage(listenerThatKeepsDeliveries(), next).InARow.ShouldBe(1);
    }
}
