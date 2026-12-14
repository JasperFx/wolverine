using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6561. <c>storage flush</c> started the whole host, so the web server bound its port. Next to a live instance of
/// the application on the same machine that failed with "address already in use", and as a Cloud Run Job or a
/// Kubernetes CronJob it bound a port it never used. It now starts the Wolverine runtime alone
/// </summary>
public class storage_flush_starts_only_wolverine_6561
{
    [Fact]
    public async Task flush_runs_beside_an_application_holding_the_port()
    {
        // Stands in for the live instance of the application
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;

        var step = new CountingStep("catch-up", processed: 2);
        var otherService = new RecordingHostedService();

        var builder = Host.CreateDefaultBuilder()
            .ConfigureWebHostDefaults(web =>
            {
                web.UseUrls($"http://127.0.0.1:{port}");
                web.Configure(app => app.Run(context => context.Response.WriteAsync("hello")));
            })
            .ConfigureServices(services => services.AddSingleton<IHostedService>(otherService))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Services.DisableAllExternalWolverineTransports();
                opts.Services.AddSingleton<IDurabilityPassStep>(step);
            });

        var input = new StorageInput
        {
            HostBuilder = builder,
            Action = StorageCommandAction.flush
        };

        // Before: IOException "address already in use" from Kestrel, out of host.StartAsync()
        var succeeded = await new StorageCommand().Execute(input);

        succeeded.ShouldBeTrue();
        step.Calls.ShouldBe(1);

        // Only Wolverine was started
        otherService.Started.ShouldBeFalse();
    }

    public class RecordingHostedService : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
