using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace TutorialSamples.Resiliency;

// A pause belongs to the host, so this test has a host of its own
public class an_outage_pauses_the_queue : IAsyncLifetime
{
    private readonly ScriptedPaymentGateway theGateway = new();
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder(["--environment=Development"]);
        builder.Services.AddSingleton<IPaymentGateway>(theGateway);

        builder.UseWolverine(opts =>
        {
            opts.OnlyDiscover("TutorialSamples.Resiliency");
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "resiliency");

            PaymentQueue.Configure(opts);
            PaymentQueue.MakeDurable(opts);
            ResiliencyPolicies.Configure(opts);
        });

        builder.Services.AddResourceSetupOnStartup();

        theHost = builder.Build();
        await theHost.StartAsync();

        // A ChargeCard that an earlier run left waiting in the durable queue
        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    #region sample_resiliency_test_pause

    [Fact]
    public async Task an_outage_pauses_the_payment_queue()
    {
        var paymentId = Guid.NewGuid();
        theGateway.FailWith<GatewayDownException>(paymentId, times: 1);

        // Start waiting before the message goes out, so a quick pause isn't missed
        var paused = theHost.GetRuntime().Tracker
            .WaitForListenerStatusAsync("payments", ListeningStatus.Paused, 10.Seconds());

        // No tracked session this time. The message goes back in the queue and
        // stays there, so there's no "finished" for a session to wait for
        await theHost.MessageBus().SendAsync(new ChargeCard(paymentId, 100m));

        await paused;

        // One attempt, and the queue has stopped rather than trying again
        theGateway.Attempts[paymentId].ShouldBe(1);
    }

    #endregion
}
