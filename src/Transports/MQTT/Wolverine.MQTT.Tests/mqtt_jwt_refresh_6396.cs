using System.Text;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using NSubstitute;
using Shouldly;
using Wolverine.MQTT.Internals;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-6396. The JWT refresh of an MQTT connection, on virtual time: every wait the refresher asks for is recorded and
/// the run stops after a set number of them. Two defects are covered: one failed refresh used to end the loop for
/// good, and a reconnect used to present the token the transport started with.
/// </summary>
public class mqtt_jwt_refresh_6396
{
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(30);

    private readonly MqttClientOptions _clientOptions = new();
    private readonly FakeTarget _target = new();
    private readonly List<TimeSpan> _waits = [];
    private readonly HashSet<int> _failingCalls = [];
    private int _calls;
    private int _maxWaits;
    private CancellationTokenSource _stop = new();

    private Task<byte[]> nextToken()
    {
        var call = Interlocked.Increment(ref _calls);
        if (_failingCalls.Contains(call))
        {
            throw new InvalidOperationException($"identity provider is down (call {call})");
        }

        return Task.FromResult(Encoding.UTF8.GetBytes("token-" + call));
    }

    private MqttJwtRefresher buildRefresher(TimeSpan? period = null)
    {
        var jwt = new MqttJwtAuthenticationOptions(nextToken, period ?? Period);
        return new MqttJwtRefresher(jwt, _clientOptions, _target, NullLogger.Instance, "test", virtualDelay);
    }

    private async Task virtualDelay(TimeSpan time, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _waits.Add(time);

        if (_waits.Count >= _maxWaits)
        {
            await _stop.CancelAsync();
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task runAsync(MqttJwtRefresher refresher, int maxWaits)
    {
        _maxWaits = maxWaits;
        _stop = new CancellationTokenSource();
        await refresher.RunAsync(_stop.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static string text(byte[]? bytes) => bytes is null ? "(none)" : Encoding.UTF8.GetString(bytes);

    [Fact]
    public async Task re_authenticates_on_the_refresh_period()
    {
        await runAsync(buildRefresher(), maxWaits: 3);

        _waits.ShouldBe([Period, Period, Period]);
        _target.Tokens.ShouldBe(["token-1", "token-2"]);
    }

    [Fact]
    public async Task a_refreshed_token_is_what_the_next_reconnect_presents()
    {
        await runAsync(buildRefresher(), maxWaits: 2);

        text(_clientOptions.AuthenticationData).ShouldBe("token-1");
    }

    [Fact]
    public async Task a_failed_token_fetch_is_retried_with_backoff_and_the_loop_keeps_going()
    {
        _failingCalls.Add(1);
        _failingCalls.Add(2);

        var refresher = buildRefresher();
        await runAsync(refresher, maxWaits: 5);

        // Failed at the first refresh, retried after 1s and 2s, then back on the period
        _waits.ShouldBe([Period, 1.Seconds(), 2.Seconds(), Period, Period]);
        _target.Tokens.ShouldBe(["token-3", "token-4"]);
        refresher.Reauthentications.ShouldBe(2);
    }

    [Fact]
    public async Task a_refused_re_authentication_is_retried_too()
    {
        _target.FailuresBeforeSuccess = 1;

        await runAsync(buildRefresher(), maxWaits: 3);

        _waits.ShouldBe([Period, 1.Seconds(), Period]);
        _target.Tokens.ShouldBe(["token-2"]);
        text(_clientOptions.AuthenticationData).ShouldBe("token-2");
    }

    [Fact]
    public async Task a_provider_that_keeps_failing_is_retried_at_the_last_delay()
    {
        for (var i = 1; i <= 20; i++) _failingCalls.Add(i);

        await runAsync(buildRefresher(), maxWaits: 8);

        _waits.ShouldBe([
            Period, 1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 30.Seconds(), 30.Seconds(), 30.Seconds()
        ]);
        _target.Tokens.ShouldBeEmpty();
    }

    [Fact]
    public void retry_delays_never_exceed_the_refresh_period()
    {
        MqttJwtRefresher.RetryDelay(1, 3.Seconds()).ShouldBe(1.Seconds());
        MqttJwtRefresher.RetryDelay(3, 3.Seconds()).ShouldBe(3.Seconds());
        MqttJwtRefresher.RetryDelay(10, 1.Hours()).ShouldBe(30.Seconds());
    }

    [Fact]
    public async Task nothing_is_sent_while_disconnected()
    {
        _target.IsConnected = false;

        await runAsync(buildRefresher(), maxWaits: 3);

        _waits.ShouldBe([Period, Period, Period]);
        _calls.ShouldBe(0);
        _target.Tokens.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_first_connection_uses_the_startup_token_without_asking_again()
    {
        var refresher = buildRefresher();
        await refresher.ApplyStartupTokenAsync();

        await refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken);

        _calls.ShouldBe(1);
        text(_clientOptions.AuthenticationData).ShouldBe("token-1");
        _clientOptions.AuthenticationMethod.ShouldBe(MqttJwtAuthenticationOptions.OAuth2Jwt);
    }

    [Fact]
    public async Task a_reconnect_presents_a_new_token()
    {
        var refresher = buildRefresher();
        await refresher.ApplyStartupTokenAsync();
        await refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken);

        // The connection drops and the managed client reconnects
        await refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken);
        text(_clientOptions.AuthenticationData).ShouldBe("token-2");

        await refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken);
        text(_clientOptions.AuthenticationData).ShouldBe("token-3");
    }

    [Fact]
    public async Task a_reconnect_keeps_the_last_token_when_the_callback_fails()
    {
        var refresher = buildRefresher();
        await refresher.ApplyStartupTokenAsync();
        await refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken);

        _failingCalls.Add(2);
        await Should.NotThrowAsync(() =>
            refresher.PrepareConnectAsync(_clientOptions, TestContext.Current.CancellationToken));

        text(_clientOptions.AuthenticationData).ShouldBe("token-1");
    }

    [Fact]
    public async Task the_managed_client_prepares_every_connection_attempt()
    {
        var inner = Substitute.For<IMqttClient>();
        var presented = new List<string>();
        inner.IsConnected.Returns(false, false, true);
        inner.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                presented.Add(text(call.Arg<MqttClientOptions>().AuthenticationData));
                return Task.FromResult(new MqttClientConnectResult());
            });

        var managed = new ManagedMqttClient(inner);
        var refresher = buildRefresher();
        managed.BeforeConnectAsync = refresher.PrepareConnectAsync;
        await refresher.ApplyStartupTokenAsync();

        await managed.StartAsync(new ManagedMqttClientOptions { ClientOptions = _clientOptions });

        presented.ShouldBe(["token-1"]);
        await managed.StopAsync();
    }

    [Fact]
    public async Task stopping_ends_the_loop()
    {
        var jwt = new MqttJwtAuthenticationOptions(nextToken, Period);
        var refresher = new MqttJwtRefresher(jwt, _clientOptions, _target, NullLogger.Instance, "test",
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        // Stopping straight after starting used to fault the loop: it read the token of an already disposed source
        for (var i = 0; i < 50; i++)
        {
            refresher.Start();
            refresher.IsRunning.ShouldBeTrue();

            refresher.Stop();

            refresher.IsRunning.ShouldBeFalse();
            await refresher.Current.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    internal class FakeTarget : IMqttReauthenticationTarget
    {
        public bool IsConnected { get; set; } = true;
        public int FailuresBeforeSuccess { get; set; }
        public List<string> Tokens { get; } = [];
        private int _attempts;

        public Task ReauthenticateAsync(byte[] token, CancellationToken cancellationToken)
        {
            _attempts++;
            if (_attempts <= FailuresBeforeSuccess)
            {
                throw new InvalidOperationException("the broker refused the re-authentication");
            }

            Tokens.Add(Encoding.UTF8.GetString(token));
            return Task.CompletedTask;
        }
    }
}
