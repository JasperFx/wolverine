using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
#region sample_pingpong_worker
using Messages;
using Wolverine;

namespace Pinger;

public class Worker(IServiceScopeFactory scopes, ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // IMessageBus is a scoped service, so a long running service like
        // this one makes a scope of its own to get one
        await using var scope = scopes.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var pingNumber = 0;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            pingNumber++;
            logger.LogInformation("Sending Ping #{Number}", pingNumber);

            // Routed to the Ponger by the PublishMessage<Ping>() rule in Program.cs
            await bus.PublishAsync(new Ping(pingNumber));
        }
    }
}
#endregion
