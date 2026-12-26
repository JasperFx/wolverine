using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Weasel.Postgresql.Migrations;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6361. With a database per tenant, a tenant's actor is saved in a Marten session on the tenant's database, but its
// reminders live in the main message store, the only database with the actor tables. The reminder changes cannot go
// into the tenant's transaction, so they are written right after its commit: a declared reminder is created, fires on
// the tenant's actor and advances, and reminders the actor schedules or cancels itself land in the main store
public abstract class marten_tenant_database_actor_reminders_6361<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6361");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        TenantBeaconActor.Counts.Clear();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();

        // GH-6983: databases beside the run's own, so named after it
        var red = await databaseFor(conn, RunScope.SiblingDatabase("actors_6361_red"));
        var blue = await databaseFor(conn, RunScope.SiblingDatabase("actors_6361_blue"));

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TenantBeaconActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.DatabaseSchemaName = Schema;
                    m.MultiTenantedDatabases(tenancy =>
                    {
                        tenancy.AddSingleTenantDatabase(red, "red");
                        tenancy.AddSingleTenantDatabase(blue, "blue");
                    });
                }).IntegrateWithWolverine(x =>
                {
                    x.MessageStorageSchemaName = $"{Schema}_control";
                    x.TransportSchemaName = $"{Schema}_queues";
                    x.MainDatabaseConnectionString = Servers.PostgresConnectionString;
                });

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tenant-beacons", 2));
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

    private static async Task<string> databaseFor(NpgsqlConnection conn, string name)
    {
        if (!await conn.DatabaseExists(name))
        {
            await new DatabaseSpecification().BuildDatabase(conn, name);
        }

        return new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Database = name }.ConnectionString;
    }

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message, string tenant) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds())
        .ExecuteAndWaitAsync(c => c.SendAsync(message, new DeliveryOptions { TenantId = tenant }).AsTask());

    private async Task<IReadOnlyList<ActorReminder>> remindersAsync(Guid id, string tenant) =>
        await theRegistry.RemindersAsync(new Uri($"actor://tenant-beacon/{tenant}/{id}"),
            TestContext.Current.CancellationToken);

    private async Task<TenantBeaconActor?> loadAsync(Guid id, string tenant)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession(tenant);
        return await session.LoadAsync<TenantBeaconActor>(id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_tenant_actors_declared_reminder_is_kept_in_the_main_store_and_fires_and_advances()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartTenantBeacon(id), "red");

        // The actor itself is in the tenant's database
        (await loadAsync(id, "red")).ShouldNotBeNull();

        var before = (await remindersAsync(id, "red")).Single();
        before.Name.ShouldBe("pulse");
        before.TenantId.ShouldBe("red");

        // It fires on the tenant's actor, more than once, so each delivery advanced it
        await Poll.UntilAsync(() => Task.FromResult(TenantBeaconActor.Counts.GetValueOrDefault(id) >= 2),
            20.Seconds());

        await Poll.UntilAsync(async () => (await loadAsync(id, "red"))?.Pulses >= 2, 10.Seconds());

        var after = (await remindersAsync(id, "red")).Single();
        after.NextDue.ShouldBeGreaterThan(before.NextDue);

        // The same id in another tenant is another actor, with no reminders until it starts
        (await remindersAsync(id, "blue")).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_tenant_actor_schedules_and_cancels_its_own_reminder()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartTenantBeacon(id), "blue");

        await sendAsync(new ScheduleTenantWakeUp(id), "blue");
        (await remindersAsync(id, "blue")).Select(x => x.Name).OrderBy(x => x)
            .ShouldBe(["pulse", "wake-up"]);

        await sendAsync(new CancelTenantWakeUp(id), "blue");
        (await remindersAsync(id, "blue")).Select(x => x.Name).ShouldBe(["pulse"]);

        (await loadAsync(id, "blue"))!.WakeUpsScheduled.ShouldBe(1);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("tenant-beacon")]
[ActorReminder("pulse", typeof(TenantPulse), IntervalSeconds = 1)]
public class TenantBeaconActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, int> Counts = new();

    public Guid Id { get; set; }

    // The stored count, as opposed to the static one the test polls
    public int Pulses { get; set; }

    public int WakeUpsScheduled { get; set; }

    public static TenantBeaconActor Start(StartTenantBeacon command) => new() { Id = command.Id };

    public void Handle(TenantPulse pulse)
    {
        Pulses++;
        Counts.AddOrUpdate(Id, 1, (_, n) => n + 1);
    }

    public void Handle(ScheduleTenantWakeUp command)
    {
        WakeUpsScheduled++;
        ScheduleReminder("wake-up", new TenantPulse(), DateTimeOffset.UtcNow.AddHours(1));
    }

    public void Handle(CancelTenantWakeUp command) => CancelReminder("wake-up");
}

public record StartTenantBeacon(Guid Id);

public record ScheduleTenantWakeUp(Guid Id);

public record CancelTenantWakeUp(Guid Id);

public class TenantPulse;

// The backends this specification runs on
public class marten_tenant_database_actor_reminders_6361_on_postgresql
    : marten_tenant_database_actor_reminders_6361<PostgresqlActors>;
