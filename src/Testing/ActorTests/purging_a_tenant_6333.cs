using Bobcat;
using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6333. IActorRegistry.PurgeTenantAsync() reaches every node: each one drops its own copies of the tenant's actors and
// the reminders its slots hold in memory for them, so a purged actor's reminder never comes due again
public abstract class purging_a_tenant_6333<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6333");

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        PurgeableActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async ValueTask DisposeAsync()
    {
        _hosts.Reverse();
        foreach (var host in _hosts.ToArray())
        {
            host.GetRuntime().Agents.DisableHealthChecks();
            await host.StopAsync();
            host.Dispose();
        }
    }

    private async Task<IHost> startHostAsync(DurabilityMode mode)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorTenantPurge";
                opts.Durability.Mode = mode;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<PurgeableActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<PurgeableActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "purgeable", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    private static bool isLoadedOn(IHost host, string identity)
    {
        var actors = host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        var slot = actors.SlotFor(type, identity, tenant);
        return slot.IsOwned && slot.TryFind(identity, out var activation) && activation.IsLoaded;
    }

    private static Task startAsync(IHost host, Guid id, string tenant) =>
        host.MessageBus().SendAsync(new StartPurgeable(id), new DeliveryOptions { TenantId = tenant }).AsTask();

    [Fact]
    public async Task every_node_drops_its_copies_of_the_purged_tenants_actors()
    {
        var one = await startHostAsync(DurabilityMode.Balanced);
        var two = await startHostAsync(DurabilityMode.Balanced);

        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // One of the tenant's actors in each node's slot
        var actors = one.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("purgeable")!;
        Guid onSlot(int slot)
        {
            while (true)
            {
                var id = Guid.NewGuid();
                var identity = $"actor://purgeable/acme/{id}";
                if (actors.SlotFor(type, identity, "acme").Index == slot) return id;
            }
        }

        var onOne = onSlot(slotsOn(one).Single().Index);
        var onTwo = onSlot(slotsOn(two).Single().Index);
        var identityOnOne = $"actor://purgeable/acme/{onOne}";
        var identityOnTwo = $"actor://purgeable/acme/{onTwo}";

        await startAsync(one, onOne, "acme");
        await startAsync(one, onTwo, "acme");

        await Poll.UntilAsync(() => isLoadedOn(one, identityOnOne) && isLoadedOn(two, identityOnTwo), 30.Seconds());

        // GH-6415. An actor is in memory before its registry row is written after its first commit
        var registry = one.Services.GetRequiredService<IActorRegistry>();
        await Poll.UntilAsync(async () =>
            await registry.FindAsync(new Uri(identityOnOne), TestContext.Current.CancellationToken) != null &&
            await registry.FindAsync(new Uri(identityOnTwo), TestContext.Current.CancellationToken) != null, 30.Seconds());

        // Purged from node one, which does not own the slot of the second actor
        (await registry.PurgeTenantAsync("acme", TestContext.Current.CancellationToken)).ShouldBe(2);

        await Poll.UntilAsync(() => !isLoadedOn(one, identityOnOne) && !isLoadedOn(two, identityOnTwo), 30.Seconds());
        (await registry.FindAsync(new Uri(identityOnTwo), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task a_purged_actors_recurring_reminder_does_not_come_due_again()
    {
        var host = await startHostAsync(DurabilityMode.Solo);

        var id = Guid.NewGuid();
        var identity = $"actor://purgeable/acme/{id}";
        await startAsync(host, id, "acme");

        // The reminder is in the slot's memory and firing
        await Poll.UntilAsync(() => PurgeableActor.Ticks.GetValueOrDefault(id) >= 2, 30.Seconds());

        var registry = host.Services.GetRequiredService<IActorRegistry>();
        (await registry.PurgeTenantAsync("acme", TestContext.Current.CancellationToken)).ShouldBe(1);

        // Anything already on its way into the mailbox finishes first
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var ticks = PurgeableActor.Ticks[id];

        // Due every 250ms, so several more would have fired by now
        (await SpecAssert.ContinuallyAsync("PurgeableActor.Ticks[id]", () => PurgeableActor.Ticks[id], ticks, 2.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("PurgeableActor.Ticks[id] stays ticks for 2.Seconds()");

        (await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeNull();
        isLoadedOn(host, identity).ShouldBeFalse();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("purgeable")]
public class PurgeableActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Ticks = new();

    public static void Reset() => Ticks.Clear();

    public Guid Id { get; set; }

    public static PurgeableActor Start(StartPurgeable command)
    {
        var actor = new PurgeableActor { Id = command.Id };
        actor.ScheduleReminder("tick", new PurgeableTick(), 250.Milliseconds());
        return actor;
    }

    public void Handle(PurgeableTick tick) => Ticks.AddOrUpdate(Id, 1, (_, n) => n + 1);
}

public record StartPurgeable(Guid Id);

// A reminder's message is always for the actor whose reminder it is
public class PurgeableTick;

// The backends this specification runs on
public class purging_a_tenant_6333_on_postgresql : purging_a_tenant_6333<PostgresqlActors>;

public class purging_a_tenant_6333_on_sqlserver : purging_a_tenant_6333<SqlServerActors>;
