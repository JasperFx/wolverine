using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Pinger;

// A BackgroundService that sends a new PingMessage every second
public class PingerService(IServiceScopeFactory scopes, ILogger<PingerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // IMessageBus is a scoped service, so a long running service makes its own scope
        await using var scope = scopes.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var count = 0;

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            count++;
            logger.LogInformation("Sending ping #{Number}", count);

            // Routed to the "ping-pong-pings" exchange by Program.cs
            await bus.SendAsync(new PingMessage(count));
        }
    }
}
