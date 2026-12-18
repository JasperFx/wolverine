using JasperFx.Core;
using Shouldly;
using Wolverine.MQTT.Internals;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// #6756. The wait before reconnecting after an established connection dropped
/// </summary>
public class mqtt_reconnect_backoff_6756
{
    private readonly MqttReconnectBackoff theBackoff = new();

    [Fact]
    public void a_connection_that_stayed_up_reconnects_at_once()
    {
        theBackoff.DelayAfterDrop(MqttReconnectBackoff.StableConnection, 5.Seconds()).ShouldBe(TimeSpan.Zero);
        theBackoff.DelayAfterDrop(10.Minutes(), 5.Seconds()).ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void a_short_lived_connection_waits_the_auto_reconnect_delay_doubled_for_each_one_in_a_row()
    {
        theBackoff.DelayAfterDrop(100.Milliseconds(), 5.Seconds()).ShouldBe(5.Seconds());
        theBackoff.DelayAfterDrop(100.Milliseconds(), 5.Seconds()).ShouldBe(10.Seconds());
        theBackoff.DelayAfterDrop(100.Milliseconds(), 5.Seconds()).ShouldBe(20.Seconds());
        theBackoff.DelayAfterDrop(100.Milliseconds(), 5.Seconds()).ShouldBe(40.Seconds());

        theBackoff.ShortLivedConnections.ShouldBe(4);
    }

    [Fact]
    public void the_delay_stops_growing_at_the_maximum()
    {
        for (var i = 0; i < 100; i++)
        {
            theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Seconds());
        }

        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Seconds()).ShouldBe(MqttReconnectBackoff.MaximumDelay);
    }

    [Fact]
    public void an_auto_reconnect_delay_above_the_maximum_is_still_honoured()
    {
        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Minutes()).ShouldBe(5.Minutes());
        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Minutes()).ShouldBe(5.Minutes());
    }

    [Fact]
    public void a_connection_that_stayed_up_starts_the_count_again()
    {
        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Seconds());
        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Seconds());

        theBackoff.DelayAfterDrop(1.Minutes(), 5.Seconds()).ShouldBe(TimeSpan.Zero);
        theBackoff.ShortLivedConnections.ShouldBe(0);

        theBackoff.DelayAfterDrop(TimeSpan.Zero, 5.Seconds()).ShouldBe(5.Seconds());
    }
}
