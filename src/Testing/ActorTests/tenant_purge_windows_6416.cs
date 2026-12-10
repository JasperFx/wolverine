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

// GH-6416. The two windows GH-6412 left open, where a tenant purge could leave behind a reminder written by a message that
// was running for one of the tenant's actors:
//   1. the purge lands after the message's last check for it, before its transaction commits
//   2. a tenant deregistration (GH-5840) on one node deleted the rows before the other nodes marked their running messages
// PostgreSQL only: holding a message open across a purge relies on the purge's delete not waiting on the message's
// uncommitted insert, which is PostgreSQL's behaviour and not SQL Server's
public class tenant_purge_windows_6416 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();

    private const string Schema = "actors_6416";

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        PurgeWindowActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async ValueTask DisposeAsync()
    {
        ActorExecution.AfterRemindersAppliedForTesting = null;
        PurgeWindowActor.Gate.TrySetResult();

        _hosts.Reverse();
        foreach (var host in _hosts.ToArray())
        {
            host.GetRuntime().Agents.DisableHealthChecks();
            await host.StopAsync();
            host.Dispose();
        }
    }

    private async Task<IHost> startHostAsync()
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "TenantPurgeWindows";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<PurgeWindowActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<PurgeWindowActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "windows", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    private static ActorSlot slotOf(IHost host, string identity)
    {
        var actors = host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant);
    }

    // Two nodes, one slot each, and an actor of tenant acme whose slot is on node two
    private async Task<(IHost One, IHost Two, Guid Id, string Identity)> startActorOnNodeTwoAsync()
    {
        var one = await startHostAsync();
        var two = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        var actors = one.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("window")!;
        var slotOnTwo = slotsOn(two).Single().Index;
        Guid id;
        string identity;
        do
        {
            id = Guid.NewGuid();
            identity = $"actor://window/acme/{id}";
        } while (actors.SlotFor(type, identity, "acme").Index != slotOnTwo);

        await one.MessageBus().SendAsync(new StartPurgeWindow(id), new DeliveryOptions { TenantId = "acme" });
        var registry = one.Services.GetRequiredService<IActorRegistry>();
        await Poll.UntilAsync(async () =>
            await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken) != null, 60.Seconds());

        return (one, two, id, identity);
    }

    private static async Task waitUntilIdleAsync(IHost host, string identity)
    {
        var slot = slotOf(host, identity);
        await Poll.UntilAsync(() => !(slot.TryFind(identity, out var activation) && activation.IsRunning), 30.Seconds());
    }

    private static async Task shouldHaveNoRemindersAsync(IHost two, IActorRegistry registry, string identity)
    {
        slotOf(two, identity).Reminders.Find(identity, "later").ShouldBeNull();
        (await registry.RemindersAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeEmpty();

        // Nor does the message keep the purged actor in memory or register it again
        (slotOf(two, identity).TryFind(identity, out var activation) && activation.IsLoaded).ShouldBeFalse();
        (await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task a_purge_between_the_last_check_and_the_commit_does_not_leave_the_new_reminder_behind()
    {
        var (one, two, id, identity) = await startActorOnNodeTwoAsync();
        var registry = one.Services.GetRequiredService<IActorRegistry>();

        // Hold the message after it applied its reminder changes, its last look for a purge before it commits
        var atCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ActorExecution.AfterRemindersAppliedForTesting = async actor =>
        {
            if (actor != identity) return;
            atCommit.TrySetResult();
            await commit.Task;
        };

        await one.MessageBus().SendAsync(new ScheduleLater(id), new DeliveryOptions { TenantId = "acme" });
        await atCommit.Task.WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);

        // The purge marks the message and deletes the tenant's rows, which cannot see its uncommitted reminder
        (await registry.PurgeTenantAsync("acme", TestContext.Current.CancellationToken)).ShouldBe(1);

        commit.TrySetResult();
        await waitUntilIdleAsync(two, identity);

        await shouldHaveNoRemindersAsync(two, registry, identity);
    }

    [Fact]
    public async Task deregistering_a_tenant_on_one_node_holds_against_a_message_running_on_another()
    {
        var (one, two, id, identity) = await startActorOnNodeTwoAsync();
        var registry = one.Services.GetRequiredService<IActorRegistry>();

        // A message that schedules a reminder is running on node two
        await one.MessageBus().SendAsync(new ScheduleWhileHeld(id), new DeliveryOptions { TenantId = "acme" });
        await PurgeWindowActor.Entered.Task.WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);

        // The operator tool takes the tenant out, starting with node one
        await one.GetRuntime().DeregisterTenantAsync("acme", TestContext.Current.CancellationToken);
        (await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeNull();

        // Node two's message finishes after the rows are gone, before node two is told
        PurgeWindowActor.Gate.TrySetResult();
        await PurgeWindowActor.Finished.Task.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        await waitUntilIdleAsync(two, identity);

        await shouldHaveNoRemindersAsync(two, registry, identity);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("window")]
public class PurgeWindowActor : Actor
{
    public static TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset()
    {
        Gate.TrySetResult();
        Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Guid Id { get; set; }

    public static PurgeWindowActor Start(StartPurgeWindow command) => new() { Id = command.Id };

    public void Handle(ScheduleLater command) => ScheduleReminder("later", new PurgeWindowTick(), 1.Hours());

    public async Task Handle(ScheduleWhileHeld command)
    {
        Entered.TrySetResult();
        await Gate.Task;
        ScheduleReminder("later", new PurgeWindowTick(), 1.Hours());
        Finished.TrySetResult();
    }

    public void Handle(PurgeWindowTick tick)
    {
    }
}

public record StartPurgeWindow(Guid Id);

public record ScheduleLater(Guid Id);

public record ScheduleWhileHeld(Guid Id);

// A reminder's message is always for the actor whose reminder it is
public class PurgeWindowTick;
