using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Redis.Internal;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.Redis.Tests;

// GH-6986. A Redis stream listener moves its due scheduled entries to the stream on a timer of its own. Its waits between
// polls ignored the listener's cancellation, so stopping the listener waited out the rest of the wait: up to
// ScheduledJobPollingTime (5 seconds by default), or ScheduledJobFirstExecution right after it started. A node stopping
// an actor slot on Redis kept that slot for those seconds, and its actors went on handling the steps they sent
// themselves until their whole run was over. Stopping the listener now cuts the wait short.
public class a_listener_stops_without_waiting_for_its_scheduled_poll_6986
{
    [Fact]
    public async Task stopping_the_listener_does_not_wait_for_the_next_scheduled_poll()
    {
        var streamKey = $"stop-6986-{Guid.NewGuid():N}";

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // Long enough that waiting it out shows, and the first poll is over before the listener stops
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 30.Seconds();

                opts.UseRedisTransport(RedisContainerFixture.ConnectionString).AutoProvision();
                opts.ListenToRedisStream(streamKey, "g1").BlockTimeout(100.Milliseconds());
                opts.Services.AddResourceSetupOnStartup();
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var agent = runtime.Endpoints.ActiveListeners().Single(x => x.Uri.OriginalString.Contains(streamKey));

        // The scheduled poll has run once and is in its 30 second wait
        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();
        await agent.StopAndDrainAsync();
        stopwatch.Stop();

        stopwatch.Elapsed.ShouldBeLessThan(5.Seconds());
    }
}
