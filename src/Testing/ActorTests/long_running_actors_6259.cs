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
        var id = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartImport(id, 20, ChunkWorkMilliseconds: 50));

        await Poll.UntilAsync(() => ImportActor.Applied.Count(x => x.Id == id) >= 3, 30.Seconds());

        // Pause sits in the mailbox between two steps, so the import answers it while it runs
        await _host.MessageBus().SendAsync(new PauseImport(id));
        await Poll.UntilAsync(() => ImportActor.Parked.ContainsKey(id), 30.Seconds());

        var paused = ImportActor.Applied.Count(x => x.Id == id);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        ImportActor.Applied.Count(x => x.Id == id).ShouldBe(paused);

        await _host.MessageBus().SendAsync(new ResumeImport(id));
        await Poll.UntilAsync(() => ImportActor.Finished.ContainsKey(id), 60.Seconds());

        ImportActor.Applied.Where(x => x.Id == id).Select(x => x.Chunk).ToArray()
            .ShouldBe(Enumerable.Range(0, 20).ToArray());
    }

    // The same as above, with a slot restart as the gap
    [Fact]
    public async Task a_stepped_import_survives_its_slot_moving_and_applies_every_chunk_once()
    {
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

        // The observer saw the step start, progress and end
        var seen = _observer.Seen.Where(x => x.ActorUri == actor.ToString()).Select(x => x.Transition).ToArray();
        seen.First().ShouldBe(ActorProgressTransition.Started);
        seen.ShouldContain(ActorProgressTransition.Progressed);
        seen.Last().ShouldBe(ActorProgressTransition.Cancelled);

        // Nothing is running any more, so there is nothing to cancel
        (await theRegistry.CancelStepAsync(actor, TestContext.Current.CancellationToken)).Outcome
            .ShouldBe(ActorControlOutcome.Refused);
    }
}


public class RecordingProgressObserver : IActorProgressObserver
{
    public readonly ConcurrentQueue<ActorProgress> Seen = new();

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

public class long_running_actors_6259_on_rabbitmq : long_running_actors_6259<RabbitMqActors>;
