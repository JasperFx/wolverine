using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Actors;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;

namespace Wolverine.Bobcat.Tests.ActorReminders6901;

// GH-6901. WolverineSpec.ResetAsync() cleared every message store, which deleted an actor's reminder row, but the
// actor's slot kept the reminder in memory. A later specification that used the same actor id got a reminder nobody set.
// IHost.ResetResourceState() had the same fault (GH-6875), fixed in a code path ResetAsync() does not go through

public record OpenTally([property: SagaIdentity] Guid Id);
public record TallyOpened(Guid Id);
public record CloseOverdueTally;
public record TallyClosed(Guid Id);

// Opening a tally sets its reminder, due in 15 minutes
[Actor("tally")]
[ActorReminder("close", typeof(CloseOverdueTally), IntervalSeconds = 900)]
public class Tally : EventSourcedActor
{
    public static readonly ConcurrentBag<Guid> Reminded = [];

    public Guid Id { get; set; }

    public static TallyOpened Start(OpenTally command) => new(command.Id);

    public TallyClosed Handle(CloseOverdueTally reminder)
    {
        Reminded.Add(Id);
        return new(Id);
    }

    public void Apply(TallyOpened e) => Id = e.Id;
    public void Apply(TallyClosed e) { }
}

/// <summary>The application's clock, moved by hand: nothing else in the test moves it</summary>
public class OffsetClock : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

public class reset_forgets_actor_reminders_6901 : IAsyncLifetime
{
    private const string Schema = "bobcat_actors_6901";

    private readonly OffsetClock _clock = new();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Tally>();
                opts.Services.AddSingleton<TimeProvider>(_clock);

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);

                // A slot looks for due reminders on its own every second, by default
                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(Schema, 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_reminder_is_forgotten_after_ResetAsync()
    {
        var spec = new TallySpec(_host);
        var id = Guid.NewGuid();

        // One specification opens a tally, which sets its reminder
        await spec.WhenReceived(new OpenTally(id));
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var actor = new Uri($"actor://tally/{id}");
        (await registry.RemindersAsync(actor, TestContext.Current.CancellationToken)).Count.ShouldBe(1);

        await spec.ResetAsync(TestContext.Current.CancellationToken);
        (await registry.RemindersAsync(actor, TestContext.Current.CancellationToken)).Count.ShouldBe(0);

        // The next one uses the same id, sets no reminder, and lets 16 minutes pass
        await spec.GivenEvents<Tally>(id, new TallyOpened(id));
        _clock.Offset = 16.Minutes();
        (await SpecAssert.ContinuallyAsync(() => !Tally.Reminded.Contains(id), 3.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("Tally.Reminded stays without id for 3.Seconds()");
    }
}

public class TallySpec(IHost host) : WolverineSpec(host);
