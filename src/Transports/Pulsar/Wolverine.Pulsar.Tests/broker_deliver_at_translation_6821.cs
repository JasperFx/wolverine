using DotPulsar;
using JasperFx.Core;
using Shouldly;
using Xunit;

namespace Wolverine.Pulsar.Tests;

/// <summary>
///     GH-6821. A scheduled time is computed from the application's clock, but Pulsar judges deliver-at on its own real
///     clock. The sender hands the broker real now + (scheduled - application now), so a test clock held ahead of or
///     behind real time still delays the message by exactly the amount the application asked for. No broker needed.
/// </summary>
public class broker_deliver_at_translation_6821
{
    private static readonly DateTimeOffset RealNow = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void an_application_clock_ahead_of_real_time_still_delays_by_the_requested_amount()
    {
        var applicationNow = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

        PulsarSender.BrokerDeliverAt(applicationNow.Add(5.Minutes()), applicationNow, RealNow)
            .ShouldBe(RealNow.Add(5.Minutes()));
    }

    [Fact]
    public void an_application_clock_behind_real_time_still_delays_by_the_requested_amount()
    {
        var applicationNow = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Untranslated, this deliver-at is decades in the past and the broker would deliver it at once
        PulsarSender.BrokerDeliverAt(applicationNow.Add(1.Hours()), applicationNow, RealNow)
            .ShouldBe(RealNow.Add(1.Hours()));
    }

    [Fact]
    public void a_time_already_past_on_the_application_clock_is_due_at_real_now()
    {
        var applicationNow = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

        PulsarSender.BrokerDeliverAt(applicationNow.Subtract(1.Minutes()), applicationNow, RealNow).ShouldBe(RealNow);
        PulsarSender.BrokerDeliverAt(DateTimeOffset.MinValue, applicationNow, RealNow).ShouldBe(RealNow);
    }

    [Fact]
    public void a_far_future_time_does_not_overflow()
    {
        var applicationNow = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        PulsarSender.BrokerDeliverAt(DateTimeOffset.MaxValue, applicationNow, RealNow).ShouldBe(DateTimeOffset.MaxValue);
    }

    [Fact]
    public void the_scheduled_delivery_metadata_reads_the_application_clock()
    {
        var applicationNow = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock6821(applicationNow);
        var envelope = new Envelope { ScheduledTime = applicationNow.Add(10.Minutes()) };
        var outgoing = new MessageMetadata();

        var before = DateTimeOffset.UtcNow;
        PulsarSender.ApplyScheduledDelivery(envelope, outgoing, clock);
        var after = DateTimeOffset.UtcNow;

        // Ten minutes from real now, not ten minutes after a time five years ahead
        outgoing.DeliverAtTimeAsDateTimeOffset.ShouldBeInRange(
            before.Add(10.Minutes()).AddMilliseconds(-1), after.Add(10.Minutes()).AddMilliseconds(1));
    }

    [Fact]
    public void on_the_system_clock_the_scheduled_time_is_handed_over_as_is()
    {
        var scheduled = DateTimeOffset.UtcNow.AddMinutes(5);
        PulsarSender.BrokerDeliverAt(scheduled, TimeProvider.System).ShouldBe(scheduled);
    }

    private sealed class FixedClock6821(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
