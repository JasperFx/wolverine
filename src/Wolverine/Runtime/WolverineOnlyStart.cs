using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Wolverine.Runtime;

/// <summary>
///     GH-6561. Starts and stops the Wolverine runtime of a host on its own, for a command line job that runs beside the
///     application or as a Cloud Run Job or Kubernetes CronJob: <c>storage flush</c> and <c>kafka-replay</c>. Starting
///     the whole host would start every hosted service, the web server among them, which binds a port the command never
///     uses and fails with "address already in use" next to a live instance on the same machine
/// </summary>
internal static class WolverineOnlyStart
{
    public static Task StartWolverineOnlyAsync(this IHost host, CancellationToken token = default)
    {
        return runtimeOf(host).StartAsync(token);
    }

    public static Task StopWolverineOnlyAsync(this IHost host, CancellationToken token = default)
    {
        return runtimeOf(host).StopAsync(token);
    }

    private static IHostedService runtimeOf(IHost host)
    {
        return (IHostedService)host.Services.GetRequiredService<IWolverineRuntime>();
    }
}
