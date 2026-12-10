using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Internals;

/// <summary>
/// GH-6395. The public configuration of credential refresh: on by default, only built when there is a credentials
/// provider, and passed on to tenants
/// </summary>
public class credential_refresh_configuration_6395
{
    private readonly RabbitMqTransport _transport = new();
    private readonly RabbitMqTransportExpression _expression;

    public credential_refresh_configuration_6395()
    {
        _transport.ConfigureFactory(f => f.HostName = "localhost");
        _expression = new RabbitMqTransportExpression(_transport, new WolverineOptions());
    }

    [Fact]
    public void refresh_is_on_by_default()
    {
        var options = new RabbitMqCredentialRefreshOptions();
        options.Enabled.ShouldBeTrue();
        options.RefreshAtFractionOfLifetime.ShouldBe(0.8);
        options.AssertValid();
    }

    [Fact]
    public void no_refresher_without_a_credentials_provider()
    {
        // A plain user name and password: nothing to refresh, and nothing runs
        _transport.BuildCredentialRefresher(ConnectionRole.Listening).ShouldBeNull();
    }

    [Fact]
    public void a_refresher_for_a_credentials_provider_on_the_factory()
    {
        _expression.ConfigureConnection(f =>
            f.CredentialsProvider = new BasicCredentialsProvider("basic", "guest", "guest"));

        _transport.BuildCredentialRefresher(ConnectionRole.Sending).ShouldNotBeNull();
    }

    [Fact]
    public void use_credentials_provider_sets_the_factory_provider()
    {
        var provider = new BasicCredentialsProvider("basic", "guest", "guest");

        _expression.UseCredentialsProvider(provider);

        _transport.ConnectionFactory!.CredentialsProvider.ShouldBeSameAs(provider);
        _transport.ConfiguredCredentialsProvider.ShouldBeSameAs(provider);
        _transport.BuildCredentialRefresher(ConnectionRole.Listening).ShouldNotBeNull();
    }

    [Fact]
    public async Task use_credentials_provider_with_a_callback()
    {
        _expression.UseCredentialsProvider("token-source",
            _ => Task.FromResult(new Credentials("token-source", "user", "a-token", TimeSpan.FromMinutes(5))));

        var provider = _transport.ConnectionFactory!.CredentialsProvider.ShouldNotBeNull();
        provider.Name.ShouldBe("token-source");

        var credentials = await provider.GetCredentialsAsync(TestContext.Current.CancellationToken);
        credentials.Password.ShouldBe("a-token");
        credentials.ValidUntil.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void refresh_can_be_switched_off()
    {
        _expression.UseCredentialsProvider(new BasicCredentialsProvider("basic", "guest", "guest"))
            .RefreshCredentials(x => x.Enabled = false);

        _transport.BuildCredentialRefresher(ConnectionRole.Listening).ShouldBeNull();
    }

    [Fact]
    public void refresh_can_be_tuned()
    {
        _expression.RefreshCredentials(x =>
        {
            x.RefreshAtFractionOfLifetime = 0.5;
            x.RetryDelays = [TimeSpan.FromSeconds(3)];
        });

        _transport.CredentialRefresh.RefreshAtFractionOfLifetime.ShouldBe(0.5);
        _transport.CredentialRefresh.RetryDelays.ShouldBe([TimeSpan.FromSeconds(3)]);
    }

    [Fact]
    public void invalid_refresh_settings_are_refused_when_configured()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            _expression.RefreshCredentials(x => x.RefreshAtFractionOfLifetime = 1.2));
    }

    [Fact]
    public void virtual_host_tenants_share_the_provider_and_the_refresh_settings()
    {
        var provider = new BasicCredentialsProvider("basic", "guest", "guest");
        _expression.UseCredentialsProvider(provider)
            .RefreshCredentials(x => x.RefreshAtFractionOfLifetime = 0.6);

        var tenant = new RabbitMqTenant("one", "vh1").Compile(_transport);

        tenant.ConnectionFactory!.CredentialsProvider.ShouldBeSameAs(provider);
        tenant.CredentialRefresh.RefreshAtFractionOfLifetime.ShouldBe(0.6);
        tenant.CredentialRefresh.ShouldNotBeSameAs(_transport.CredentialRefresh);
    }

    [Fact]
    public void tenants_with_their_own_broker_take_the_refresh_settings()
    {
        _expression.RefreshCredentials(x => x.Enabled = false);
        _expression.AddTenant("one", new Uri("amqp://server1"));

        var tenant = _transport.Tenants["one"].Compile(_transport);

        tenant.CredentialRefresh.Enabled.ShouldBeFalse();
    }
}
