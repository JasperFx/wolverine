using System.Text;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Shouldly;
using Wolverine.MQTT.Internals;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// GH-6396. End to end against an in-process MQTTnet broker that accepts only the current token. Mosquitto, the
/// docker-compose broker, has no JWT validation without an auth plugin, so it can't show the difference. The token
/// is rotated and the broker drops the connection. Before the fix, the managed client reconnected with the token from
/// startup and was refused on every attempt; now each attempt asks the token callback, so the reconnect gets in and
/// messages flow again.
/// </summary>
public class mqtt_jwt_reconnect_presents_current_token_6396 : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly string _topic = "jwt6396/" + Guid.NewGuid().ToString("N");
    private readonly List<(string Token, bool Accepted)> _connections = [];
    private MqttServer _server = null!;
    private volatile string _currentToken = "token-1";
    private volatile string _acceptedToken = "token-1";
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());

        _server.ValidatingConnectionAsync += e =>
        {
            var token = e.AuthenticationData is null ? "(none)" : Encoding.UTF8.GetString(e.AuthenticationData);
            var accepted = token == _acceptedToken;
            lock (_connections)
            {
                _connections.Add((token, accepted));
            }

            if (!accepted)
            {
                e.ReasonCode = MqttConnectReasonCode.NotAuthorized;
            }

            return Task.CompletedTask;
        };

        await _server.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _server.StopAsync();
        _server.Dispose();
    }

    [Fact]
    public async Task a_reconnect_after_the_token_rotated_presents_the_current_token()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseMqtt(
                    mqtt => mqtt
                        .WithClientOptions(client => client.WithTcpServer("127.0.0.1", _port))
                        .WithAutoReconnectDelay(250.Milliseconds()),
                    new MqttJwtAuthenticationOptions(
                        () => Task.FromResult(Encoding.UTF8.GetBytes(_currentToken)),

                        // Long enough that no periodic re-authentication happens during the test
                        1.Hours()));

                opts.PublishMessage<JwtRotationMessage>().ToMqttTopic(_topic);
                opts.ListenToMqttTopic(_topic);
            }).StartAsync(TestContext.Current.CancellationToken);

        acceptedTokens().ShouldContain("token-1");
        await sendAndReceiveAsync("before-rotation");

        // The identity provider issues a new token, the old one is no longer accepted, and the broker drops the
        // connection, as it would when the old token expires
        _currentToken = "token-2";
        _acceptedToken = "token-2";
        foreach (var client in await _server.GetClientsAsync())
        {
            await client.DisconnectAsync(new MqttServerClientDisconnectOptions());
        }

        var transport = _host.GetRuntime().Options.Transports.OfType<MqttTransport>().Single(x => x.Protocol == "mqtt");
        (await waitForAsync(() => acceptedTokens().Contains("token-2") && transport.Client.IsConnected,
                30.Seconds()))
            .ShouldBeTrue(
                $"the reconnect should present the current token; the broker saw {string.Join(", ", _connections.Select(x => $"{x.Token}:{(x.Accepted ? "accepted" : "refused")}"))}");

        // The startup token was never offered again
        lock (_connections)
        {
            _connections.Count(x => !x.Accepted).ShouldBe(0);
        }

        await sendAndReceiveAsync("after-rotation");
    }

    private string[] acceptedTokens()
    {
        lock (_connections)
        {
            return _connections.Where(x => x.Accepted).Select(x => x.Token).ToArray();
        }
    }

    private async Task sendAndReceiveAsync(string value)
    {
        var session = await _host!.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new JwtRotationMessage(value));

        session.Received.SingleMessage<JwtRotationMessage>().Value.ShouldBe(value);
    }

    private static async Task<bool> waitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }

        return condition();
    }
}

public record JwtRotationMessage(string Value);

public static class JwtRotationMessageHandler
{
    public static void Handle(JwtRotationMessage message)
    {
        // Received is all the test needs
    }
}
