using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6412. PurgeTenantAsync and CancelStepAsync take effect on the other nodes before they answer, as pause and resume do
// since GH-6405. They used to send a message to every node and answer straight away, so a purged tenant's reminder could
// still come due on another node, and a step on another node was still running after "Accepted"
public abstract class acknowledged_purge_and_cancel_6412<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6412");

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        PurgeableActor.Reset();
        BackfillActor.Reset();
        GatedReminderActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async ValueTask DisposeAsync()
    {
        GatedReminderActor.Gate.TrySetResult();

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
                opts.ServiceName = "AcknowledgedActorControls";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<PurgeableActor>()
                    .IncludeType<BackfillActor>()
                    .IncludeType<GatedReminderActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<PurgeableActor>();
                opts.AddSagaType<BackfillActor>();
                opts.AddSagaType<GatedReminderActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "acked", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });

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

    // Two nodes, one slot each
    private async Task<(IHost One, IHost Two)> startTwoNodesAsync()
    {
        var one = await startHostAsync();
        var two = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());
        return (one, two);
    }

    private static Guid idOnSlotOf(IHost owner, string alias, string? tenant)
    {
        var actors = owner.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias(alias)!;
        var slot = slotsOn(owner).Single().Index;
        while (true)
        {
            var id = Guid.NewGuid();
            var identity = tenant == null ? $"actor://{alias}/{id}" : $"actor://{alias}/{tenant}/{id}";
            if (actors.SlotFor(type, identity, tenant).Index == slot) return id;
        }
    }

    [Fact]
    public async Task a_purge_drops_the_tenants_reminders_on_another_node_before_it_answers()
    {
        var (one, two) = await startTwoNodesAsync();

        // The tenant's actor, and its recurring reminder, are on node two
        var id = idOnSlotOf(two, "purgeable", "acme");
        var identity = $"actor://purgeable/acme/{id}";
        await one.MessageBus().SendAsync(new StartPurgeable(id), new DeliveryOptions { TenantId = "acme" });
        await Poll.UntilAsync(() => PurgeableActor.Ticks.GetValueOrDefault(id) >= 2, 60.Seconds());
        slotOf(two, identity).Reminders.Find(identity, "tick").ShouldNotBeNull();

        // Purged from node one
        var registry = one.Services.GetRequiredService<IActorRegistry>();
        (await registry.PurgeTenantAsync("acme", TestContext.Current.CancellationToken)).ShouldBe(1);

        // Gone from node two's memory by the time the purge answered
        var slot = slotOf(two, identity);
        slot.Reminders.Find(identity, "tick").ShouldBeNull();
        (slot.TryFind(identity, out var activation) && activation.IsLoaded).ShouldBeFalse();

        // A tick already on its way into the mailbox finishes; nothing comes due after that
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var ticks = PurgeableActor.Ticks[id];
        (await SpecAssert.ContinuallyAsync("PurgeableActor.Ticks[id]", () => PurgeableActor.Ticks[id], ticks, 1500.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("PurgeableActor.Ticks[id] stays ticks for 1500.Milliseconds()");

        // Nor is it left in the reminder table for the slot's next owner to load
        (await registry.RemindersAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeEmpty();
        slot.Reminders.Find(identity, "tick").ShouldBeNull();
    }

    [Fact]
    public async Task a_message_running_when_its_tenant_is_purged_does_not_bring_its_reminders_back()
    {
        var (one, two) = await startTwoNodesAsync();

        var id = idOnSlotOf(two, "gated", "acme");
        var identity = $"actor://gated/acme/{id}";
        var registry = one.Services.GetRequiredService<IActorRegistry>();
        var acme = new DeliveryOptions { TenantId = "acme" };

        await one.MessageBus().SendAsync(new StartGated(id), acme);
        await Poll.UntilAsync(async () =>
            await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken) != null, 60.Seconds());

        // A message that schedules a reminder is running on node two when the tenant is purged
        await one.MessageBus().SendAsync(new ScheduleWhileGated(id), acme);
        await GatedReminderActor.Entered.Task.WaitAsync(60.Seconds(), TestContext.Current.CancellationToken);

        (await registry.PurgeTenantAsync("acme", TestContext.Current.CancellationToken)).ShouldBe(1);

        // It finishes and commits after the purge
        GatedReminderActor.Gate.TrySetResult();
        var slot = slotOf(two, identity);
        await Poll.UntilAsync(() => GatedReminderActor.Finished.Task.IsCompleted &&
                                    !(slot.TryFind(identity, out var running) && running.IsRunning), 30.Seconds());

        // The reminder it scheduled was purged with the rest of the tenant
        slot.Reminders.Find(identity, "later").ShouldBeNull();
        (await registry.RemindersAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeEmpty();

        // GH-6416. Nor does it keep the purged actor in memory or register it again
        (slot.TryFind(identity, out var activation) && activation.IsLoaded).ShouldBeFalse();
        (await registry.FindAsync(new Uri(identity), TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task cancelling_a_step_on_another_node_cancels_it_before_it_answers()
    {
        var (one, two) = await startTwoNodesAsync();

        var id = idOnSlotOf(two, "backfill", null);
        var identity = $"actor://backfill/{id}";
        var actor = new Uri(identity);
        await one.MessageBus().SendAsync(new StartBackfill(id));
        await one.MessageBus().SendAsync(new RunBackfill(id, 2000));

        var onTwo = two.Services.GetRequiredService<IActorRegistry>();
        await Poll.UntilAsync(() => onTwo.ProgressOf(actor)?.Processed >= 3, 60.Seconds());

        var registry = one.Services.GetRequiredService<IActorRegistry>();
        var result = await registry.CancelStepAsync(actor, TestContext.Current.CancellationToken);
        result.Outcome.ShouldBe(ActorControlOutcome.Accepted);
        result.Message.ShouldContain($"on node {two.GetRuntime().Options.Durability.AssignedNodeNumber}");

        // Asked to stop on node two by the time the cancel answered, or already stopped
        (BackfillActor.CancelledAt.ContainsKey(id) ||
         (slotOf(two, identity).TryFind(identity, out var activation) && activation.IsStepCancellationRequested))
            .ShouldBeTrue();

        await Poll.UntilAsync(() => BackfillActor.CancelledAt.ContainsKey(id), 30.Seconds());
        BackfillActor.CancelledAt[id].ShouldBeLessThan(2000);
    }

    [Fact]
    public async Task cancelling_when_no_node_runs_a_step_is_refused()
    {
        var (one, two) = await startTwoNodesAsync();

        var id = idOnSlotOf(two, "backfill", null);
        var actor = new Uri($"actor://backfill/{id}");
        await one.MessageBus().SendAsync(new StartBackfill(id));
        await Poll.UntilAsync(async () =>
            await one.Services.GetRequiredService<IActorRegistry>().FindAsync(actor, TestContext.Current.CancellationToken) != null,
            60.Seconds());

        var result = await one.Services.GetRequiredService<IActorRegistry>()
            .CancelStepAsync(actor, TestContext.Current.CancellationToken);
        result.Outcome.ShouldBe(ActorControlOutcome.Refused);
        result.Message.ShouldContain("is not running a step on any node");
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[Wolverine.Attributes.WolverineIgnore]
[Actor("gated")]
public class GatedReminderActor : Actor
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

    public static GatedReminderActor Start(StartGated command) => new() { Id = command.Id };

    public async Task Handle(ScheduleWhileGated command)
    {
        Entered.TrySetResult();
        await Gate.Task;
        ScheduleReminder("later", new GatedTick(), 1.Hours());
        Finished.TrySetResult();
    }

    public void Handle(GatedTick tick)
    {
    }
}

public record StartGated(Guid Id);

public record ScheduleWhileGated(Guid Id);

// A reminder's message is always for the actor whose reminder it is
public class GatedTick;

// The backends this specification runs on
public class acknowledged_purge_and_cancel_6412_on_postgresql : acknowledged_purge_and_cancel_6412<PostgresqlActors>;

public class acknowledged_purge_and_cancel_6412_on_sqlserver : acknowledged_purge_and_cancel_6412<SqlServerActors>;
