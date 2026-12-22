using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6875. A slot reads its actors and reminders into memory as soon as its node owns it, which is while the host
// starts. A test that resets the storage after that (IHost.ResetResourceState()) deleted the rows and left the copies
// in memory, so an actor of an earlier run was still there, and its reminder still fired
public class resetting_storage_forgets_the_actors_in_memory_6875 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "actors_6875";

    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        ClockedActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<IHost> startAsync()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<ClockedActor>();
                opts.Services.AddSingleton<TimeProvider>(_clock);

                // The second host has to find what the first one left behind
                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<ClockedActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "clocked", 2));

                    // Only the tracked session delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();
                });
            }).StartAsync();
    }

    private static Task<ITrackedSession> sendAsync(IHost host, object message) => host.TrackActivity()
        .IncludeExternalTransports().Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task an_earlier_runs_actor_and_reminder_are_gone_after_the_reset()
    {
        var earlier = "clocked-" + Guid.NewGuid().ToString("N");

        // An earlier run leaves an actor behind with a reminder an hour out
        var first = await startAsync();
        await sendAsync(first, new StartClocked(earlier));
        await sendAsync(first, new SetDeadline(earlier, 1.Hours()));
        await first.StopAsync(TestContext.Current.CancellationToken);
        first.Dispose();

        // The next run's slots read both into memory while the host starts
        _host = await startAsync();
        var actors = _host.GetRuntime().ActorRuntime()!;
        foreach (var slot in actors.AllSlots()) await slot.Loaded;
        actors.AllSlots().Sum(x => x.Reminders.Count).ShouldBe(2);
        actors.AllSlots().SelectMany(x => x.Activations).ShouldNotBeEmpty();

        await _host.ResetResourceState(TestContext.Current.CancellationToken);

        // Nothing is held for rows that are gone
        actors.AllSlots().Sum(x => x.Reminders.Count).ShouldBe(0);
        actors.AllSlots().SelectMany(x => x.Activations).ShouldBeEmpty();
        actors.NextReminderDue().ShouldBeNull();

        // And this run's own actor is the only one whose deadline comes
        var mine = "clocked-" + Guid.NewGuid().ToString("N");
        await sendAsync(_host, new StartClocked(mine));
        var session = await sendAsync(_host, new SetDeadline(mine, 1.Hours()));

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());

        session.Executed.MessagesOf<DeadlineReached>().Count().ShouldBe(1);
        ClockedActor.Deadlines.GetValueOrDefault(mine).ShouldBe(1);
        ClockedActor.Deadlines.ContainsKey(earlier).ShouldBeFalse();
    }
}
