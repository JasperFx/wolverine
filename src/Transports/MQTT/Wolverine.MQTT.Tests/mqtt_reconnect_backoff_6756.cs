using Bobcat;
using JasperFx.Core;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using NSubstitute;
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

/// <summary>
/// #6756. The client turns IsConnected false before it raises DisconnectedAsync, so a send in between starts the
/// reconnect before the disconnect handler has run
/// </summary>
public class managed_client_reconnect_backoff_6756
{
    private readonly IMqttClient _inner = Substitute.For<IMqttClient>();
    private bool _connected;
    private int _connects;

    public managed_client_reconnect_backoff_6756()
    {
        _inner.IsConnected.Returns(_ => Volatile.Read(ref _connected));
        _inner.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref _connects);
            Volatile.Write(ref _connected, true);
            return Task.FromResult(new MqttClientConnectResult());
        });
    }

    [Fact]
    public async Task a_send_before_the_disconnect_event_still_waits_out_the_backoff()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var managed = new ManagedMqttClient(_inner);
        await managed.StartAsync(new ManagedMqttClientOptions
        {
            ClientOptions = new MqttClientOptions(),
            AutoReconnectDelay = 1.Seconds()
        });
        Volatile.Read(ref _connects).ShouldBe(1);

        Volatile.Write(ref _connected, false);
        await managed.EnqueueAsync("app/out", "payload");
        (await SpecAssert.ContinuallyAsync("_connects", () => Volatile.Read(ref _connects), 1, 300.Milliseconds(),
                cancellation: cancellation))
            .ShouldBeTrue("_connects stays 1 for 300.Milliseconds()");

        _inner.DisconnectedAsync += Raise.Event<Func<MqttClientDisconnectedEventArgs, Task>>(
            new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.NormalDisconnection, null, null,
                null));
        (await SpecAssert.ContinuallyAsync("_connects", () => Volatile.Read(ref _connects), 1, 300.Milliseconds(),
                cancellation: cancellation))
            .ShouldBeTrue("_connects stays 1 for 300.Milliseconds() after the disconnect");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _connects) < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50.Milliseconds(), cancellation);
        }

        Volatile.Read(ref _connects).ShouldBe(2);
        await managed.StopAsync();
    }
}
