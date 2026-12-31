using System.Diagnostics;
using Bobcat;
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

// GH-6339. Pause one actor and resume it later: its mailbox is held in order, its reminders wait and fire once on resume,
// a running step carries on, and the pause is held across a slot handover because it is on the registry row
public abstract class pause_and_resume_actors_6339<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6339");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();
        PurgeableActor.Reset();
        BackfillActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<CounterActor>()
                    .IncludeType<PurgeableActor>()
                    .IncludeType<BackfillActor>()
                    .IncludeType<UnpausableActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<CounterActor>();
                opts.AddSagaType<PurgeableActor>();
                opts.AddSagaType<BackfillActor>();
                opts.AddSagaType<UnpausableActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "pausable", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();

                    // A paused actor is never passivated, however idle
                    actors.PassivationPollingTime = 100.Milliseconds();
                    actors.ForActor<CounterActor>(x => x.IdleTimeout = 200.Milliseconds());
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        CounterActor.Release();
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAndWaitAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    private ActorSlot slotOf(string identity)
    {
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
    }

    private async Task sendIncrementsAsync(Guid id, params int[] numbers)
    {
        foreach (var number in numbers) await _host.MessageBus().SendAsync(new Increment(id, number));
    }

    [Fact]
    public async Task a_paused_actor_holds_its_messages_in_order_until_it_is_resumed()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://counter/{id}");
        await sendAndWaitAsync(new StartCounter(id));

        (await theRegistry.PauseAsync(actor, "downstream incident", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        var snapshot = await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken);
        snapshot!.Record.Status.ShouldBe(ActorStatus.Paused);
        snapshot.Record.PausedReason.ShouldBe("downstream incident");

        await sendIncrementsAsync(id, 1, 2, 3);

        // Held, and not passivated however long it sits idle
        (await SpecAssert.ContinuallyAsync("CounterActor.Counts[id]", () => CounterActor.Counts[id], 0, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("CounterActor.Counts[id] stays 0 for 1.Seconds()");
        slotOf(actor.ToString()).TryFind(actor.ToString(), out var activation).ShouldBeTrue();
        activation.IsPaused.ShouldBeTrue();
        activation.QueueCount.ShouldBe(3);

        (await theRegistry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(() => CounterActor.Counts[id] == 3);
        CounterActor.Seen[id].ShouldBe([1, 2, 3]);

        (await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken))!.Record.Status
            .ShouldBe(ActorStatus.Active);
        (await theRegistry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Refused);
    }

    // GH-7138. A storage reset forgets the paused actor, and the messages it held went with the inbox. The slot's drain used to
    // count them as still in flight, and the shutdown waited out the whole drain timeout for them
    [Fact]
    public async Task a_storage_reset_lets_go_of_the_messages_a_paused_actor_held()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://counter/{id}");
        var identity = actor.ToString();
        await sendAndWaitAsync(new StartCounter(id));

        (await theRegistry.PauseAsync(actor, "suspended", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await sendIncrementsAsync(id, 1, 2);
        await Poll.UntilAsync(() => slotOf(identity).TryFind(identity, out var held) && held.QueueCount == 2);

        await _host.ResetResourceState(TestContext.Current.CancellationToken);

        // Well under the drain timeout of 30 seconds
        theRuntime.Options.Durability.DrainTimeout.ShouldBe(30.Seconds());
        var started = Stopwatch.GetTimestamp();
        await _host.StopAsync(TestContext.Current.CancellationToken);
        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(10.Seconds());
    }

    [Fact]
    public async Task the_pause_is_held_when_the_slot_moves()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://counter/{id}");
        var identity = actor.ToString();
        await sendAndWaitAsync(new StartCounter(id));

        (await theRegistry.PauseAsync(actor, "suspended", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await sendIncrementsAsync(id, 1, 2);
        await Poll.UntilAsync(() => slotOf(identity).TryFind(identity, out var held) && held.QueueCount == 2);

        // What the slot's exclusive listener agent does when the slot moves away and back: the held messages go back to
        // the inbox, and the slot's next owner reads the pause from the registry row
        var slot = slotOf(identity);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);
        await slot.Loaded.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);

        slotOf(identity).TryFind(identity, out var activation).ShouldBeTrue();
        activation.IsPaused.ShouldBeTrue();
        activation.PausedReason.ShouldBe("suspended");

        (await SpecAssert.ContinuallyAsync("CounterActor.Counts[id]", () => CounterActor.Counts[id], 0, 1.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("CounterActor.Counts[id] stays 0 for 1.Seconds()");

        (await theRegistry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        // The held messages are received again, and applied once each
        await Poll.UntilAsync(() => CounterActor.Counts[id] == 2, 60.Seconds());
        CounterActor.Seen[id].Order().ShouldBe([1, 2]);
    }

    [Fact]
    public async Task a_reminder_due_while_paused_waits_and_fires_on_resume()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://purgeable/{id}");
        await sendAndWaitAsync(new StartPurgeable(id));
        await Poll.UntilAsync(() => PurgeableActor.Ticks.GetValueOrDefault(id) >= 1);

        (await theRegistry.PauseAsync(actor, "hold the ticks", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        // Let anything already in the mailbox finish
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var ticks = PurgeableActor.Ticks[id];

        // Due every 250ms
        (await SpecAssert.ContinuallyAsync("PurgeableActor.Ticks[id]", () => PurgeableActor.Ticks[id], ticks, 1500.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("PurgeableActor.Ticks[id] stays ticks for 1500.Milliseconds()");

        (await theRegistry.ResumeAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => PurgeableActor.Ticks[id] > ticks);
    }

    [Fact]
    public async Task a_running_step_is_not_interrupted_by_a_pause()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://backfill/{id}");
        await sendAndWaitAsync(new StartBackfill(id));
        await _host.MessageBus().SendAsync(new RunBackfill(id, 500));
        await Poll.UntilAsync(() => theRegistry.ProgressOf(actor)?.Processed >= 2);

        (await theRegistry.PauseAsync(actor, "after this step", TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        var processed = theRegistry.ProgressOf(actor)!.Processed;
        await Poll.UntilAsync(() => theRegistry.ProgressOf(actor)?.Processed > processed + 3);
        theRegistry.ProgressOf(actor)!.Transition.ShouldBe(ActorProgressTransition.Progressed);

        (await theRegistry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => BackfillActor.CancelledAt.ContainsKey(id));
    }

    [Fact]
    public async Task pause_refuses_what_cannot_be_paused()
    {
        (await theRegistry.PauseAsync(new Uri($"actor://counter/{Guid.NewGuid()}"), "x",
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.NotFound);

        var id = Guid.NewGuid();
        await sendAndWaitAsync(new StartUnpausable(id));
        (await theRegistry.PauseAsync(new Uri($"actor://unpausable/{id}"), "x",
            TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Refused);

        theRuntime.ActorRuntime()!.Describe(typeof(UnpausableActor))!.Pausable.ShouldBeFalse();
        theRuntime.ActorRuntime()!.Describe(typeof(CounterActor))!.Pausable.ShouldBeTrue();
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("unpausable", Pausable = false)]
public class UnpausableActor : Actor
{
    public Guid Id { get; set; }

    public static UnpausableActor Start(StartUnpausable command) => new() { Id = command.Id };
}

public record StartUnpausable(Guid Id);

// The backends this specification runs on
public class pause_and_resume_actors_6339_on_postgresql : pause_and_resume_actors_6339<PostgresqlActors>;

public class pause_and_resume_actors_6339_on_sqlserver : pause_and_resume_actors_6339<SqlServerActors>;
