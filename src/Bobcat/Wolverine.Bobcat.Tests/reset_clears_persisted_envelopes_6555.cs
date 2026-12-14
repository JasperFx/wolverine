using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace Wolverine.Bobcat.Tests.ResetClearsPersistedEnvelopes;

// GH-6555: a message scheduled to a local queue is durable, so a timer one specification armed stayed in the inbox
// after ResetAsync and fired during a later specification, whose act then waited on it. ResetAsync now clears
// Wolverine's persisted envelopes as well as the event stores.

public record ArmLeftoverTimer(Guid Id);
public record LeftoverTimerFired(Guid Id);

public class FiredTimers
{
    public ConcurrentBag<Guid> Ids { get; } = new();
}

public static class LeftoverTimerHandlers
{
    public static Task Handle(ArmLeftoverTimer command, IMessageContext bus)
        => bus.ScheduleAsync(new LeftoverTimerFired(command.Id), 1500.Milliseconds()).AsTask();

    public static void Handle(LeftoverTimerFired message, FiredTimers fired) => fired.Ids.Add(message.Id);
}

public sealed class LeftoverTimerHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;
    public FiredTimers Fired { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bobcat_leftover_timers";
                        m.DisableNpgsqlLogging = true;
                    })
                    .IntegrateWithWolverine();

                // Poll for due scheduled messages quickly, so a leftover timer would fire within the next act
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 100.Milliseconds();

                opts.Services.AddSingleton(Fired);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LeftoverTimerHandlers));
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class reset_clears_persisted_envelopes(LeftoverTimerHost app) : WolverineSpec(app.Host), IClassFixture<LeftoverTimerHost>
{
    [Fact]
    public async Task a_timer_one_specification_armed_never_fires_in_the_next()
    {
        var id = Guid.NewGuid();

        // The first specification arms a timer, then the suite resets between specifications
        await WhenReceived(new ArmLeftoverTimer(id));
        ThenMessageScheduled<LeftoverTimerFired>();

        // The row is written as the scheduled envelope reaches the durable queue, which the act need not wait for: let
        // it land, as a leftover from an earlier specification or run has
        var storage = app.Host.GetRuntime().Storage;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while ((await storage.Admin.FetchCountsAsync()).Scheduled == 0 && stopwatch.Elapsed < 5.Seconds())
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        (await storage.Admin.FetchCountsAsync()).Scheduled.ShouldBeGreaterThan(0);

        await ResetAsync(TestContext.Current.CancellationToken);

        // The next one runs well past the moment the timer was due
        await WhenTracked("time goes by", () => Task.Delay(3.Seconds()));

        app.Fired.Ids.ShouldNotContain(id);
        LastAct.Session.ShouldNotBeNull().AllRecordsInOrder().ShouldNotContain(x => x.Message is LeftoverTimerFired);
    }
}
