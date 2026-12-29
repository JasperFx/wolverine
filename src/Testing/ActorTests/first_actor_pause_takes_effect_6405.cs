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

// GH-6405. PauseAsync and ResumeAsync take effect on the node that owns the actor's slot before they answer, the first
// time as every other time, whether that is this node or another one. They used to send a message to every node and
// answer straight away, so the actor's first pause, whose handler was still being compiled, let a message sent right
// after it through
public abstract class first_actor_pause_takes_effect_6405<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6405");

    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async ValueTask DisposeAsync()
    {
        CounterActor.Release();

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
                opts.ServiceName = "FirstActorPause";

                // The default mode, where the issue was found
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<CounterActor>();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<CounterActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "firstpause", 2));

                    // A paused actor is never passivated, however idle, even when the passivation loop looks at it
                    // while it is being paused
                    actors.PassivationPollingTime = 50.Milliseconds();
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        _hosts.Add(host);
        return host;
    }

    private static ActorSlot[] slotsOn(IHost host) =>
        host.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    private static ActorSlot slotOf(IHost host, Uri actor)
    {
        var identity = actor.ToString();
        var actors = host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant);
    }

    private static bool isPausedOn(IHost host, Uri actor) =>
        slotOf(host, actor).TryFind(actor.ToString(), out var activation) && activation.IsPaused;

    private static async Task<Uri> startCounterAsync(IHost host, Guid id)
    {
        var registry = host.Services.GetRequiredService<IActorRegistry>();
        var actor = await registry.StartAsync(new StartCounter(id), token: TestContext.Current.CancellationToken);
        await Poll.UntilAsync(async () => await registry.FindAsync(actor, TestContext.Current.CancellationToken) != null,
            60.Seconds());
        return actor;
    }

    [Fact]
    public async Task the_first_pause_holds_a_message_sent_straight_after_it()
    {
        var host = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(host).Length == 2, 60.Seconds());

        var id = Guid.NewGuid();
        var actor = await startCounterAsync(host, id);
        var registry = host.Services.GetRequiredService<IActorRegistry>();

        // The actor's first pause
        (await registry.PauseAsync(actor, "probe", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        // Held on the owning node by the time PauseAsync answered
        isPausedOn(host, actor).ShouldBeTrue();

        await host.MessageBus().SendAsync(new Increment(id, 1));
        (await SpecAssert.ContinuallyAsync("CounterActor.Counts[id]", () => CounterActor.Counts[id], 0, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("CounterActor.Counts[id] stays 0 for 1.Seconds()");
        isPausedOn(host, actor).ShouldBeTrue();

        (await registry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        isPausedOn(host, actor).ShouldBeFalse();
        await Poll.UntilAsync(() => CounterActor.Counts[id] == 1);

        // Back to back: the last control wins, and nothing that arrives later changes that
        (await registry.PauseAsync(actor, "one", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        (await registry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        (await registry.PauseAsync(actor, "two", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        isPausedOn(host, actor).ShouldBeTrue();

        await host.MessageBus().SendAsync(new Increment(id, 2));
        (await SpecAssert.ContinuallyAsync(() => isPausedOn(host, actor), 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("isPausedOn(host, actor) stays true for 1.Seconds()");
        CounterActor.Counts[id].ShouldBe(1);

        (await registry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => CounterActor.Counts[id] == 2);
        CounterActor.Seen[id].ShouldBe([1, 2]);
    }

    [Fact]
    public async Task a_pause_through_another_node_takes_effect_on_the_owning_node_before_it_answers()
    {
        var one = await startHostAsync();
        var two = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(one).Length == 1 && slotsOn(two).Length == 1, 60.Seconds());

        // An actor whose slot is on node two, controlled from node one
        var actors = one.GetRuntime().ActorRuntime()!;
        var type = actors.TypeForAlias("counter")!;
        var slotOnTwo = slotsOn(two).Single().Index;
        Guid id;
        do
        {
            id = Guid.NewGuid();
        } while (actors.SlotFor(type, $"actor://counter/{id}", null).Index != slotOnTwo);

        var actor = await startCounterAsync(one, id);
        var registry = one.Services.GetRequiredService<IActorRegistry>();

        (await registry.PauseAsync(actor, "probe", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        isPausedOn(two, actor).ShouldBeTrue();

        await one.MessageBus().SendAsync(new Increment(id, 1));
        (await SpecAssert.ContinuallyAsync("CounterActor.Counts[id]", () => CounterActor.Counts[id], 0, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("CounterActor.Counts[id] stays 0 for 1.Seconds()");

        (await registry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        isPausedOn(two, actor).ShouldBeFalse();
        await Poll.UntilAsync(() => CounterActor.Counts[id] == 1, 60.Seconds());
    }

    [Fact]
    public async Task an_actor_being_paused_is_never_dropped_as_idle()
    {
        var host = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(host).Length == 2, 60.Seconds());

        // The passivation loop read the actor as not paused, and drops it as idle only after the pause landed: the
        // pause must survive, or the next message would find a fresh, unpaused actor
        var actor = new Uri($"actor://counter/{Guid.NewGuid()}");
        var slot = slotOf(host, actor);
        var activation = slot.Activate(actor.ToString());
        activation.Pause("probe").ShouldBeTrue();

        slot.TryRemoveIdle(activation, false).ShouldBeFalse();
        slot.TryRemoveIdle(activation, true).ShouldBeFalse();
        activation.IsDropped.ShouldBeFalse();
        slot.TryFind(actor.ToString(), out var found).ShouldBeTrue();
        found.ShouldBeSameAs(activation);

        // Purging its tenant still forgets it
        slot.TryRemoveIdle(activation, true, evenIfPaused: true).ShouldBeTrue();
    }

    [Fact]
    public async Task a_message_sent_straight_after_stop_runs_behind_the_stop()
    {
        var host = await startHostAsync();
        await Poll.UntilAsync(() => slotsOn(host).Length == 2, 60.Seconds());

        var id = Guid.NewGuid();
        var actor = await startCounterAsync(host, id);
        var registry = host.Services.GetRequiredService<IActorRegistry>();

        (await registry.StopAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await host.MessageBus().SendAsync(new Increment(id, 1));

        await Poll.UntilAsync(async () =>
            (await registry.FindAsync(actor, TestContext.Current.CancellationToken))?.Record.Status
            is null or ActorStatus.Completed, 30.Seconds());
        (await SpecAssert.ContinuallyAsync("CounterActor.Counts[id]", () => CounterActor.Counts[id], 0, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("CounterActor.Counts[id] stays 0 for 1.Seconds()");
    }
}

// The backends this specification runs on
public class first_actor_pause_takes_effect_6405_on_postgresql : first_actor_pause_takes_effect_6405<PostgresqlActors>;

public class first_actor_pause_takes_effect_6405_on_sqlserver : first_actor_pause_takes_effect_6405<SqlServerActors>;
