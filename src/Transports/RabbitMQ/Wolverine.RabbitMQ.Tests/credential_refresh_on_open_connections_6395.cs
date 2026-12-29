using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6395. A broker that authenticates with expiring tokens expects the client to pass a new token over the open
/// connection with update-secret. These run against the docker-compose broker with a dedicated user whose password is
/// rotated through the management API, and a credentials provider that says its credentials are valid for two
/// seconds, so Wolverine refreshes them on both of its connections every 1.6 seconds.
/// </summary>
public class credential_refresh_on_open_connections_6395 : IAsyncLifetime
{
    private readonly string _user = "wolverine-6395-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _clientName = "wolverine-6395-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _queueName = "credential-refresh-6395-" + Guid.NewGuid().ToString("N")[..8];
    private readonly RotatingCredentials _credentials = new();
    private RabbitManagementProbe _probe = null!;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _probe = await RabbitManagementProbe.RequireAsync(TestContext.Current.CancellationToken);

        _credentials.User = _user;
        await rotateAsync("password-1");
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _probe.DeleteUserAsync(_user);
        _probe.Dispose();
    }

    private async Task<IHost> startHostAsync(Action<RabbitMqTransportExpression>? configure = null)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "CredentialRefresh6395";

                var expression = opts.UseRabbitMq(f =>
                    {
                        f.HostName = "localhost";
                        f.Port = RabbitTesting.LanePort;
                        f.ClientProvidedName = _clientName;
                        f.NetworkRecoveryInterval = 1.Seconds();
                    })
                    .UseCredentialsProvider(_credentials)
                    .AutoProvision()
                    .AutoPurgeOnStartup();

                configure?.Invoke(expression);

                opts.PublishMessage<CredentialRefreshMessage>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName);
                opts.LocalRoutingConventionDisabled = true;
            }).StartAsync();

        return _host;
    }

    [Fact]
    public async Task both_connections_get_the_rotated_secret_and_keep_working()
    {
        var host = await startHostAsync();
        var transport = host.GetRuntime().Options.RabbitMqTransport();

        var listening = transport.ListeningConnection.CredentialRefresher.ShouldNotBeNull();
        var sending = transport.SendingConnection.CredentialRefresher.ShouldNotBeNull();

        (await _probe.GetConnectionUsersAsync(_clientName, TestContext.Current.CancellationToken)).ShouldAllBe(x => x == _user);

        await sendAndReceiveAsync(host, "before-rotation");

        // Rotate on the broker and in the provider, the way a token source issues a new token
        await rotateAsync("password-2");

        (await waitForAsync(() => listening.SecretsUpdated >= 1 && sending.SecretsUpdated >= 1, 30.Seconds()))
            .ShouldBeTrue("both connections should have passed the new secret to the broker with update-secret");

        // The connections were never replaced: the secret was updated on the open connections
        transport.ListeningConnection.IsConnected.ShouldBeTrue();
        transport.SendingConnection.IsConnected.ShouldBeTrue();
        transport.ReconnectAttempts.ShouldBe(0);

        await sendAndReceiveAsync(host, "after-first-rotation");

        // And again, on the schedule of the new credentials
        var listeningBefore = listening.SecretsUpdated;
        var sendingBefore = sending.SecretsUpdated;
        await rotateAsync("password-3");

        (await waitForAsync(
                () => listening.SecretsUpdated > listeningBefore && sending.SecretsUpdated > sendingBefore,
                30.Seconds()))
            .ShouldBeTrue("the refresh should be rescheduled from the lifetime of the new credentials");

        await sendAndReceiveAsync(host, "after-second-rotation");
        transport.ReconnectAttempts.ShouldBe(0);
    }

    [Fact]
    public async Task refreshing_resumes_after_the_connection_is_recovered()
    {
        var host = await startHostAsync();
        var transport = host.GetRuntime().Options.RabbitMqTransport();
        var listening = transport.ListeningConnection.CredentialRefresher.ShouldNotBeNull();

        await sendAndReceiveAsync(host, "before-kill");

        (await _probe.WaitForConnectionAsync(_clientName, 30.Seconds(), TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await _probe.ForceCloseConnectionsAsync(_clientName, TestContext.Current.CancellationToken)).ShouldBeGreaterThan(0);

        // The client's automatic recovery authenticates through the same provider
        (await waitForAsync(() => transport.ReconnectAttempts >= 2, 60.Seconds()))
            .ShouldBeTrue("both connections should have been recovered");

        var before = listening.SecretsUpdated;
        await rotateAsync("password-after-recovery");

        (await waitForAsync(() => listening.SecretsUpdated > before, 30.Seconds()))
            .ShouldBeTrue("the recovered connection's secret should be refreshed too");

        await sendAndReceiveAsync(host, "after-recovery");
    }

    [Fact]
    public async Task nothing_is_refreshed_when_the_refresh_is_switched_off()
    {
        var host = await startHostAsync(x => x.RefreshCredentials(o => o.Enabled = false));
        var transport = host.GetRuntime().Options.RabbitMqTransport();

        transport.ListeningConnection.CredentialRefresher.ShouldBeNull();
        transport.SendingConnection.CredentialRefresher.ShouldBeNull();

        await sendAndReceiveAsync(host, "no-refresh");
    }

    [Fact]
    public async Task plain_user_and_password_runs_no_refresh()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq(f =>
                {
                    f.HostName = "localhost";
                    f.Port = RabbitTesting.LanePort;
                    f.UserName = _user;
                    f.Password = _credentials.Password;
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        var transport = _host.GetRuntime().Options.RabbitMqTransport();
        transport.ListeningConnection.CredentialRefresher.ShouldBeNull();
        transport.SendingConnection.CredentialRefresher.ShouldBeNull();
    }

    private async Task rotateAsync(string password)
    {
        await _probe.SetUserAsync(_user, password);
        _credentials.Password = password;
    }

    private async Task sendAndReceiveAsync(IHost host, string value)
    {
        var session = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new CredentialRefreshMessage(value));

        session.Received.SingleMessage<CredentialRefreshMessage>().Value.ShouldBe(value);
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

    /// <summary>
    /// Stands in for an OAuth2 or IAM token source: whatever secret is current, said to be valid for two seconds
    /// </summary>
    internal class RotatingCredentials : ICredentialsProvider
    {
        public string User { get; set; } = "guest";
        public string Password { get; set; } = "guest";

        public string Name => "rotating-6395";

        public Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new Credentials(Name, User, Password, TimeSpan.FromSeconds(2)));
        }
    }
}

public record CredentialRefreshMessage(string Value);

public static class CredentialRefreshMessageHandler
{
    public static void Handle(CredentialRefreshMessage message)
    {
        // Received is all the tests need
    }
}
