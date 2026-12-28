using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6257. A Marten document actor's reminders are written by the Marten session that saves the actor
public abstract class marten_actor_reminders_6257<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6257");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        BeaconActor.Counts.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BeaconActor>()
                    .IncludeType<LighthouseActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "beacons", 1));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });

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
    public async Task a_declared_reminder_fires_and_advances_with_the_document()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartBeacon(id));

        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var before = (await registry.RemindersAsync(new Uri($"actor://beacon/{id}"), TestContext.Current.CancellationToken))
            .Single();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (BeaconActor.Counts.GetValueOrDefault(id) < 2)
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        // The handler counts before its transaction commits, so wait for the second pulse to be stored rather than a
        // fixed time, which a loaded machine can outrun
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await Poll.UntilAsync(async () =>
        {
            await using var session = store.QuerySession();
            var beacon = await session.LoadAsync<BeaconActor>(id, TestContext.Current.CancellationToken);
            return beacon?.Pulses >= 2;
        }, 20.Seconds());

        var after = (await registry.RemindersAsync(new Uri($"actor://beacon/{id}"), TestContext.Current.CancellationToken))
            .Single();
        after.NextDue.ShouldBeGreaterThan(before.NextDue);
    }

    // GH-7017: the changes used to go out as one command, and PostgreSQL refuses to prepare one that holds two statements
    [Fact]
    public async Task one_message_can_change_several_reminders()
    {
        var id = Guid.NewGuid();

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new OpenLighthouse(id));
        (await reminderNamesAsync(id)).ShouldBe(["bulb", "lens"]);

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new RefitLighthouse(id));
        (await reminderNamesAsync(id)).ShouldBe(["lens", "paint"]);
    }

    private async Task<string[]> reminderNamesAsync(Guid id)
    {
        var reminders = await _host.Services.GetRequiredService<IActorRegistry>()
            .RemindersAsync(new Uri($"actor://lighthouse/{id}"), TestContext.Current.CancellationToken);
        return reminders.Select(x => x.Name).Order().ToArray();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("beacon")]
[ActorReminder("pulse", typeof(Pulse), IntervalSeconds = 1)]
public class BeaconActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, int> Counts = new();

    public Guid Id { get; set; }

    // The stored count, as opposed to the static one the test polls
    public int Pulses { get; set; }

    public static BeaconActor Start(StartBeacon command) => new() { Id = command.Id };

    public void Handle(Pulse pulse)
    {
        Pulses++;
        Counts.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }
}

public record StartBeacon(Guid Id);

public class Pulse;

[WolverineIgnore]
[Actor("lighthouse")]
public class LighthouseActor : Actor, IRevisioned
{
    public Guid Id { get; set; }

    public static LighthouseActor Start(OpenLighthouse command)
    {
        var lighthouse = new LighthouseActor { Id = command.Id };
        lighthouse.ScheduleReminder("bulb", new Inspect(), 1.Hours());
        lighthouse.ScheduleReminder("lens", new Inspect(), 1.Hours());
        return lighthouse;
    }

    public void Handle(RefitLighthouse command)
    {
        CancelReminder("bulb");
        ScheduleReminder("paint", new Inspect(), 1.Hours());
    }

    public void Handle(Inspect inspect)
    {
    }
}

public record OpenLighthouse(Guid Id);

public record RefitLighthouse(Guid Id);

public class Inspect;

// The backends this specification runs on
public class marten_actor_reminders_6257_on_postgresql : marten_actor_reminders_6257<PostgresqlActors>;

public class marten_actor_reminders_6257_on_rabbitmq : marten_actor_reminders_6257<RabbitMqActors>;
