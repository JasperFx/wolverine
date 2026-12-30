using Bobcat;
using System.Collections.Concurrent;
using System.Diagnostics;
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

// GH-6259. Long-running work as actors: stepped work that survives its slot moving, a long-running step cancelled from
// outside the mailbox while it reports progress, and an actor type with slots of its own
public abstract class long_running_actors_6259<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6259");

    private IHost _host = null!;
    private readonly RecordingProgressObserver _observer = new();

    public async ValueTask InitializeAsync()
    {
        ImportActor.Reset();
        BackfillActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<ImportActor>()
                    .IncludeType<BackfillActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<ImportActor>();
                opts.AddSagaType<BackfillActor>();

                opts.Services.AddSingleton<IActorProgressObserver>(_observer);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "work", 2));

                    // Heavy imports: three slots of their own, one import running in each
                    actors.ForActor<ImportActor>(x =>
                    {
                        x.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "imports", 3));
                        x.MaxConcurrentActorsPerSlot = 1;
                    });
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private WolverineRuntime theRuntime => _host.GetRuntime();

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    [Fact]
    public void an_actor_type_can_have_slots_of_its_own()
    {
        var import = theRuntime.ActorRuntime()!.TypeForAlias("import")!;
        import.Topology.Name.ShouldBe(Backend.SlotTopologyName(Schema, "imports"));
        import.Topology.Slots.Length.ShouldBe(3);
        import.Topology.MaxConcurrentActorsPerSlot.ShouldBe(1);

        theRuntime.ActorRuntime()!.TypeForAlias("backfill")!.Topology.Name.ShouldBe(Backend.SlotTopologyName(Schema, "work"));

        // Solo: this node listens to every slot of both topologies, so it owns them all
        theRuntime.ActorRuntime()!.AllSlots().Count().ShouldBe(5);
        theRuntime.ActorRuntime()!.AllSlots().ShouldAllBe(x => x.IsOwned);
    }

    // #6268. When actors had their own slot route, every step an actor sent itself went through the slot's PostgreSQL
    // queue and waited for its next poll (about 5s), and these two tests timed out. On global partitioning a step goes
    // through the local shortcut to the slot's companion queue, so they pass with the original budgets, no queue
    // notifications and no broker
    [Fact]
    public async Task a_stepped_import_pauses_and_resumes_between_steps_and_applies_every_chunk_once()
    {
        Backend.SkipWhenARunningHandlerBlocksOtherWrites();

        var id = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartImport(id, 20, ChunkWorkMilliseconds: 50));

        await Poll.UntilAsync(() => ImportActor.Applied.Count(x => x.Id == id) >= 3, 30.Seconds());

        // Pause sits in the mailbox between two steps, so the import answers it while it runs
        await _host.MessageBus().SendAsync(new PauseImport(id));
        await Poll.UntilAsync(() => ImportActor.Parked.ContainsKey(id), 30.Seconds());

        var paused = ImportActor.Applied.Count(x => x.Id == id);
        (await SpecAssert.ContinuallyAsync("ImportActor.Applied.Count(x => x.Id == id)", () => ImportActor.Applied.Count(x => x.Id == id), paused, 500.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("ImportActor.Applied.Count(x => x.Id == id) stays paused for 500.Milliseconds()");

        await _host.MessageBus().SendAsync(new ResumeImport(id));
        await Poll.UntilAsync(() => ImportActor.Finished.ContainsKey(id), 60.Seconds());

        ImportActor.Applied.Where(x => x.Id == id).Select(x => x.Chunk).ToArray()
            .ShouldBe(Enumerable.Range(0, 20).ToArray());
    }

    // The same as above, with a slot restart as the gap
    [Fact]
    public async Task a_stepped_import_survives_its_slot_moving_and_applies_every_chunk_once()
    {
        Backend.SkipWhenARunningHandlerBlocksOtherWrites();

        var id = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartImport(id, 30, ChunkWorkMilliseconds: 50));

        await Poll.UntilAsync(() => ImportActor.Applied.Count(x => x.Id == id) >= 5, 30.Seconds());

        // Pause and resume sit in the mailbox between steps, so the import stays responsive while it runs. Paused,
        // the next step arrives and is parked
        await _host.MessageBus().SendAsync(new PauseImport(id));
        await Poll.UntilAsync(() => ImportActor.Parked.ContainsKey(id), 30.Seconds());
        var appliedBeforeTheMove = ImportActor.Applied.Count(x => x.Id == id);

        // The slot moves in the middle of the run: it drains, forgets the import, and the next owner loads it again
        var identity = $"actor://import/{id}";
        theRuntime.ActorRuntime()!.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        var slot = theRuntime.ActorRuntime()!.SlotFor(type, identity, tenant);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        await _host.MessageBus().SendAsync(new ResumeImport(id));
        await Poll.UntilAsync(() => ImportActor.Finished.ContainsKey(id), 60.Seconds());

        appliedBeforeTheMove.ShouldBeLessThan(30);
        var chunks = ImportActor.Applied.Where(x => x.Id == id).Select(x => x.Chunk).ToArray();
        chunks.ShouldBe(Enumerable.Range(0, 30).ToArray());
    }

    [Fact]
    public async Task self_sent_steps_do_not_wait_for_a_poll()
    {
        var id = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartImport(id, 50));

        // 50 steps through a poll-bound slot queue would take about 50 x 5s. The local shortcut keeps them on this node
        await Poll.UntilAsync(() => ImportActor.Finished.ContainsKey(id), 30.Seconds());

        var times = ImportActor.AppliedAt.Where(x => x.Id == id).Select(x => x.Timestamp).ToArray();
        var gaps = times.Zip(times.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds)
            .OrderBy(x => x).ToArray();

        var report =
            $"ACTOR-STEP-LATENCY steps={gaps.Length} min={gaps.First():F1}ms median={gaps[gaps.Length / 2]:F1}ms p95={gaps[(int)(gaps.Length * 0.95)]:F1}ms max={gaps.Last():F1}ms avg={gaps.Average():F1}ms";
        Console.WriteLine(report);
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        // The PostgreSQL-queue slots measured min 4.39s / avg 4.98s per step (#6268)
        gaps.Average().ShouldBeLessThan(500);
        gaps.Last().ShouldBeLessThan(2000);
    }

    [Fact]
    public async Task a_long_running_step_is_cancelled_from_outside_its_mailbox_and_reports_progress()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://backfill/{id}");
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new StartBackfill(id));

        await _host.MessageBus().SendAsync(new RunBackfill(id, 500));

        // Long enough for progress to get past the observer's throttle
        await Poll.UntilAsync(() => theRegistry.ProgressOf(actor)?.Processed >= 15, 30.Seconds());

        var progress = theRegistry.ProgressOf(actor)!;
        progress.Total.ShouldBe(500);
        progress.Step.ShouldStartWith("page ");
        progress.NodeNumber.ShouldBe(1);

        (await theRegistry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(() => BackfillActor.CancelledAt.ContainsKey(id), 30.Seconds());
        await Poll.UntilAsync(() => theRegistry.ProgressOf(actor)?.Transition == ActorProgressTransition.Cancelled);

        BackfillActor.CancelledAt[id].ShouldBeLessThan(500);

        // The observer saw the step start, progress and end. GH-7094: it hears about the end just after the step is over
        await _observer.EndOf(actor.ToString());
        var seen = _observer.Seen.Where(x => x.ActorUri == actor.ToString()).Select(x => x.Transition).ToArray();
        seen.First().ShouldBe(ActorProgressTransition.Started);
        seen.ShouldContain(ActorProgressTransition.Progressed);
        seen.Last().ShouldBe(ActorProgressTransition.Cancelled);

        // Nothing is running any more, so there is nothing to cancel
        (await theRegistry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Refused);
    }
}


// GH-6334 / GH-6335 / GH-6338. How a long-running step reports how it ended, and what it reports while it runs
public class actor_step_reporting
{
    private static async Task<(IHost Host, RecordingProgressObserver Observer)> startAsync(
        Action<ActorOptions>? configure = null)
    {
        var observer = new RecordingProgressObserver();
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BackfillActor>();
                new PostgresqlActors().PersistMessages(opts, "actor_step_reporting");
                opts.AddSagaType<BackfillActor>();
                opts.Services.AddSingleton<IActorProgressObserver>(observer);

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => new PostgresqlActors().UseSlots(opts, t, "actor_step_reporting", "steps", 1));
                    configure?.Invoke(actors);
                });
            }).StartAsync();

        return (host, observer);
    }

    private static ActorStep stepOf(IHost host, string actor, CancellationToken token) =>
        new(actor, null, null, host.GetRuntime(), token);

    // GH-6334
    [Fact]
    public async Task a_step_cancelled_from_outside_is_reported_as_cancelled()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        var step = stepOf(host, "actor://backfill/cancelled", CancellationToken.None);
        step.Cancel();
        step.End(true, null);

        (await observer.EndOf("actor://backfill/cancelled")).Transition.ShouldBe(ActorProgressTransition.Cancelled);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // GH-6334. The application stopping cancels the step's token (GH-6452: and a slot handover whose drain timed out
    // interrupts it). The message runs again on the slot's next owner, so the step was interrupted, not cancelled
    [Fact]
    public async Task a_step_whose_token_was_cancelled_by_anything_else_is_reported_as_interrupted()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        using var shutdown = new CancellationTokenSource();
        var step = stepOf(host, "actor://backfill/interrupted", shutdown.Token);
        await shutdown.CancelAsync();
        step.IsCancellationRequested.ShouldBeTrue();
        step.End(false, new OperationCanceledException());

        (await observer.EndOf("actor://backfill/interrupted")).Transition.ShouldBe(ActorProgressTransition.Interrupted);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // GH-6335. A report dropped by the throttle is published once the throttle window closes, so observers do not hold
    // a stale value through a quiet stretch
    [Fact]
    public async Task the_last_report_before_a_quiet_stretch_is_published_when_the_window_closes()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        var step = stepOf(host, "actor://backfill/quiet", CancellationToken.None);

        // Both inside the throttle window that the start of the step opened, so both are dropped for now
        step.Report(1000, 1_000_000);
        step.Report(250_000);
        observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed).ShouldBe(0);

        // ...and the latest of them is published once the window closes, with nothing else reported
        await Poll.UntilAsync(() => observer.Seen.Any(x => x.Transition == ActorProgressTransition.Progressed), 5.Seconds());
        (await SpecAssert.ContinuallyAsync("observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed)", () => observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed), 1, ActorStep.Throttle * 2, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed) stays 1 for ActorStep.Throttle * 2");

        var progressed = observer.Seen.Where(x => x.Transition == ActorProgressTransition.Progressed).ToArray();
        progressed.Length.ShouldBe(1);
        progressed[0].Processed.ShouldBe(250_000);

        step.End(true, null);
        (await observer.EndOf("actor://backfill/quiet")).Transition.ShouldBe(ActorProgressTransition.Completed);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // GH-6335. The end of a step cancels a pending trailing report, so nothing is published after the end
    [Fact]
    public async Task ending_a_step_cancels_its_pending_trailing_report()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        var step = stepOf(host, "actor://backfill/ended", CancellationToken.None);
        step.Report(5);
        step.End(true, null);

        (await SpecAssert.ContinuallyAsync("observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed)", () => observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed), 0, ActorStep.Throttle * 2, cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("observer.Seen.Count(x => x.Transition == ActorProgressTransition.Progressed) stays 0 for ActorStep.Throttle * 2");
        (await observer.EndOf("actor://backfill/ended")).Transition.ShouldBe(ActorProgressTransition.Completed);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // GH-6338
    [Fact]
    public async Task a_step_declares_how_long_it_may_go_without_reporting()
    {
        var (host, observer) = await startAsync();
        using var _ = host;

        var step = stepOf(host, "actor://backfill/declared", CancellationToken.None);
        step.Progress.ExpectedProgressWithin.ShouldBeNull();

        step.ExpectProgressWithin(2.Minutes());
        step.Progress.ExpectedProgressWithin.ShouldBe(2.Minutes());

        step.End(true, null);
        (await observer.EndOf("actor://backfill/declared")).ExpectedProgressWithin.ShouldBe(2.Minutes());

        Should.Throw<ArgumentOutOfRangeException>(() => step.ExpectProgressWithin(TimeSpan.Zero));
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // GH-6338. A default on the actor type, or on ActorOptions for every actor type, applies from the start of a step
    [Fact]
    public async Task a_default_on_the_actor_type_applies_from_the_start_of_a_step()
    {
        var (host, observer) = await startAsync(actors =>
        {
            actors.ExpectProgressWithin = 5.Minutes();
            actors.ForActor<BackfillActor>(x => x.ExpectProgressWithin = 1.Minutes());
        });
        using var _ = host;

        var step = stepOf(host, "actor://backfill/defaulted", CancellationToken.None);
        await Poll.UntilAsync(() => !observer.Seen.IsEmpty);
        observer.Seen.First().ExpectedProgressWithin.ShouldBe(1.Minutes());
        step.End(true, null);

        host.GetRuntime().ActorRuntime()!.Describe(typeof(BackfillActor))!.ExpectProgressWithin.ShouldBe(1.Minutes());
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public class RecordingProgressObserver : IActorProgressObserver
{
    public readonly ConcurrentQueue<ActorProgress> Seen = new();

    /// <summary>GH-7094. An observer hears how a step ended just after the step is over, so wait for it</summary>
    public async Task<ActorProgress> EndOf(string actorUri)
    {
        await Poll.UntilAsync(() => endOf(actorUri) != null);
        return endOf(actorUri)!;
    }

    private ActorProgress? endOf(string actorUri) => Seen.LastOrDefault(x => x.ActorUri == actorUri &&
        x.Transition is not (ActorProgressTransition.Started or ActorProgressTransition.Progressed));

    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        Seen.Enqueue(progress);
        return ValueTask.CompletedTask;
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("import")]
public class ImportActor : Actor
{
    public static readonly ConcurrentQueue<(Guid Id, int Chunk)> Applied = new();
    public static readonly ConcurrentQueue<(Guid Id, int Chunk, long Timestamp)> AppliedAt = new();
    public static readonly ConcurrentDictionary<Guid, bool> Finished = new();
    public static readonly ConcurrentDictionary<Guid, bool> Parked = new();

    public static void Reset()
    {
        Applied.Clear();
        AppliedAt.Clear();
        Finished.Clear();
        Parked.Clear();
    }

    public Guid Id { get; set; }
    public int Cursor { get; set; }
    public int Total { get; set; }
    public bool Paused { get; set; }
    public bool HasParkedStep { get; set; }

    // How long each chunk's work takes. A local self-sent step takes about a millisecond, so without some work a short
    // import can finish before a test gets a pause into its mailbox
    public int ChunkWorkMilliseconds { get; set; }

    // One chunk per message: the cursor is saved in the same transaction as the chunk's work, and the next step is a
    // message the actor sends itself through the outbox
    public static (ImportActor, ImportChunk) Start(StartImport command) =>
        (new ImportActor { Id = command.Id, Total = command.Chunks, ChunkWorkMilliseconds = command.ChunkWorkMilliseconds },
            new ImportChunk(command.Id));

    public void Handle(PauseImport command) => Paused = true;

    public ImportChunk? Handle(ResumeImport command)
    {
        Paused = false;
        if (!HasParkedStep) return null;

        HasParkedStep = false;
        return new ImportChunk(Id);
    }

    public async Task<ImportChunk?> Handle(ImportChunk chunk)
    {
        if (ChunkWorkMilliseconds > 0 && !Paused) await Task.Delay(ChunkWorkMilliseconds);

        if (Paused)
        {
            HasParkedStep = true;
            Parked[Id] = true;
            return null;
        }

        Applied.Enqueue((Id, Cursor));
        AppliedAt.Enqueue((Id, Cursor, Stopwatch.GetTimestamp()));
        Cursor++;

        if (Cursor < Total) return new ImportChunk(Id);

        Finished[Id] = true;
        MarkCompleted();
        return null;
    }
}

public record StartImport(Guid Id, int Chunks, int ChunkWorkMilliseconds = 0);

public record ImportChunk(Guid Id);

public record PauseImport(Guid Id);

public record ResumeImport(Guid Id);

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("backfill")]
public class BackfillActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> CancelledAt = new();

    public static void Reset() => CancelledAt.Clear();

    public Guid Id { get; set; }

    public static BackfillActor Start(StartBackfill command) => new() { Id = command.Id };

    // A long-running step: one handler call with checkpoints of its own, cancelled through its ActorStep
    public async Task Handle(RunBackfill command, ActorStep step)
    {
        for (var page = 0; page < command.Pages; page++)
        {
            if (step.IsCancellationRequested)
            {
                CancelledAt[Id] = page;
                return;
            }

            step.Report(page + 1, command.Pages, $"page {page}");

            try
            {
                await Task.Delay(50, step.Cancellation);
            }
            catch (OperationCanceledException)
            {
                // Seen at the top of the loop
            }
        }
    }
}

public record StartBackfill(Guid Id);

public record RunBackfill(Guid Id, int Pages);

// The backends this specification runs on
public class long_running_actors_6259_on_postgresql : long_running_actors_6259<PostgresqlActors>;

public class long_running_actors_6259_on_sqlserver : long_running_actors_6259<SqlServerActors>;
