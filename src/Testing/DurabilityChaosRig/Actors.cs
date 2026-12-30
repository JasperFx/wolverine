using JasperFx;
using Marten;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace DurabilityChaosRig;

/// <summary>
///     GH-6937. The actor workload: <c>CHAOS_ACTORS=1</c> (Marten store only). The workers share the actors' slots in a
///     Balanced cluster, so a fault that takes a worker away moves its slots. The slots are sharded PostgreSQL queues
///     (<c>CHAOS_TRANSPORT=pgqueue</c>) or RabbitMQ queues (<c>CHAOS_TRANSPORT=rabbit</c>). Five kinds of actor run at
///     once:
///     <list type="bullet">
///         <item>
///             a population of document actors (<see cref="ChaosActor" />) and event-sourced actors
///             (<see cref="ChaosEventActor" />) that the producer's batches go to, each message to the actor its id maps
///             to; a share of those messages makes its actor send a numbered message on to another actor
///         </item>
///         <item><see cref="ChaosStepper" />: sends itself its next step and keeps its cursor in its state</item>
///         <item><see cref="ChaosReminderActor" />: an interval reminder, and a one-time reminder armed by every tick</item>
///         <item><see cref="ChaosLongStepActor" />: a long <see cref="ActorStep" /> with checkpoints outside its state</item>
///     </list>
///     Every handler writes its ledger row in the actor's own transaction, and the actors keep counts (and the
///     population an order-free hash) of what they applied, so <see cref="ActorLedger" /> can hold each actor's own state
///     against the ledger. See the "Actors" section of README.md for the checks and the knobs.
/// </summary>
public static class ChaosActors
{
    public static bool Enabled => Environment.GetEnvironmentVariable("CHAOS_ACTORS") == "1";

    private static int number(string variable, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), out var value) ? value : fallback;

    /// <summary><c>CHAOS_ACTOR_COUNT</c>: how many actors share the producer's messages. 40 by default</summary>
    public static int Population => Math.Max(1, number("CHAOS_ACTOR_COUNT", 40));

    /// <summary>
    ///     <c>CHAOS_ACTOR_STORE</c>: how the population keeps its state. <c>both</c> (the default) makes every other
    ///     actor event-sourced, <c>doc</c> makes them all Marten documents and <c>events</c> all event-sourced
    /// </summary>
    public static string Store => Environment.GetEnvironmentVariable("CHAOS_ACTOR_STORE") is { Length: > 0 } store
        ? store
        : "both";

    /// <summary><c>CHAOS_ACTOR_SLOTS</c>: how many slots the actor topology has. 4 by default</summary>
    public static int SlotCount => Math.Max(1, number("CHAOS_ACTOR_SLOTS", 4));

    /// <summary>
    ///     <c>CHAOS_ACTOR_HOPS</c>: the share of the producer's messages whose actor sends a message on to another
    ///     actor. 0.3 by default, 0 for none
    /// </summary>
    public static double HopShare =>
        double.TryParse(Environment.GetEnvironmentVariable("CHAOS_ACTOR_HOPS"), out var share) ? share : 0.3;

    /// <summary><c>CHAOS_ACTOR_STEPPERS</c>: how many stepped actors run. 4 by default, 0 for none</summary>
    public static int Steppers => Math.Max(0, number("CHAOS_ACTOR_STEPPERS", 4));

    /// <summary><c>CHAOS_ACTOR_REMINDERS</c>: how many actors with reminders run. 4 by default, 0 for none</summary>
    public static int ReminderActors => Math.Max(0, number("CHAOS_ACTOR_REMINDERS", 4));

    /// <summary><c>CHAOS_ACTOR_LONGSTEPS</c>: how many actors run long steps. 2 by default, 0 for none</summary>
    public static int LongSteppers => Math.Max(0, number("CHAOS_ACTOR_LONGSTEPS", 2));

    /// <summary><c>CHAOS_ACTOR_STEP_PAGES</c>: the pages of one long step, each with its own checkpoint. 20 by default</summary>
    public static int StepPages => Math.Max(1, number("CHAOS_ACTOR_STEP_PAGES", 20));

    /// <summary><c>CHAOS_ACTOR_STEP_PAGE_MS</c>: how long one page of a long step takes. 250 by default</summary>
    public static int StepPageMilliseconds => Math.Max(1, number("CHAOS_ACTOR_STEP_PAGE_MS", 250));

    /// <summary>
    ///     <c>CHAOS_ACTOR_STUBBORN=1</c>: a long step ignores its cancellation and runs its pages to the end, so a node
    ///     that is asked to stop still has a handler running when the drain (<c>CHAOS_DRAIN_SECONDS</c>) gives up on it
    /// </summary>
    public static bool Stubborn => Environment.GetEnvironmentVariable("CHAOS_ACTOR_STUBBORN") == "1";

    /// <summary>The interval of <see cref="ChaosReminderActor" />'s declared reminder</summary>
    public const int TickSeconds = 2;

    /// <summary>
    ///     <c>CHAOS_FENCE=1</c> turns the database queue fence on, <c>CHAOS_FENCE=0</c> turns it off, and unset leaves
    ///     Wolverine's default: since 7.5 (GH-7056) that is on for actor slots on PostgreSQL queues in a Balanced cluster
    /// </summary>
    public static bool? Fenced => Environment.GetEnvironmentVariable("CHAOS_FENCE") switch
    {
        "1" => true,
        "0" => false,
        _ => null
    };

    /// <summary>
    ///     GH-7057. <c>CHAOS_RABBIT_SAC=1</c> declares the RabbitMQ slot queues with a single active consumer, so the
    ///     broker hands a slot's messages to one node at a time, and <c>0</c> without one; unset leaves Wolverine's default,
    ///     which since 7.5 is a single active consumer for actor slot queues. The driver deletes the slot queues before
    ///     each run, since RabbitMQ refuses to declare an existing queue again with other arguments
    /// </summary>
    public static bool? SingleActiveConsumer => Environment.GetEnvironmentVariable("CHAOS_RABBIT_SAC") switch
    {
        "1" => true,
        "0" => false,
        _ => null
    };

    public const string RabbitSlotBaseName = "chaos-actors";
    public const string PostgresSlotBaseName = "chaos_actors";

    /// <summary>
    ///     True once the driver has told the producer to stop. The actors that drive themselves (steppers, reminders,
    ///     long steps) read it to finish, so the ledger has an end to be checked against
    /// </summary>
    public static bool Stopping => File.Exists(Path.Combine(Node.Dir, "stop-producing"));

    // ---- Who is who: every id is a pure function, so the report can work it out again -------------------------

    public static int BucketOf(Guid messageId) => (int)((uint)messageId.GetHashCode() % (uint)Population);

    /// <summary>The actor a message from the producer goes to</summary>
    public static Guid ActorFor(Guid messageId) => ActorId(BucketOf(messageId));

    public static Guid ActorId(int bucket) => new($"0000c4a0-0000-0000-0000-{bucket:D12}");

    public static bool IsEventSourced(int bucket) => Store switch
    {
        "doc" => false,
        "events" => true,
        _ => bucket % 2 == 1
    };

    /// <summary>
    ///     The actor a message's hop goes to: one to three actors along, so with both kinds in the population a
    ///     document actor sends to event-sourced actors and to document actors, and the other way round
    /// </summary>
    public static int HopBucketOf(Guid messageId)
    {
        var along = 1 + (int)((ulong)HashOf(messageId) % 3);
        return (BucketOf(messageId) + along) % Population;
    }

    public static Guid StepperId(int index) => new($"0000c4a1-0000-0000-0000-{index:D12}");
    public static Guid ReminderActorId(int index) => new($"0000c4a2-0000-0000-0000-{index:D12}");
    public static Guid LongStepperId(int index) => new($"0000c4a3-0000-0000-0000-{index:D12}");

    /// <summary>Order-free: the XOR of a 64-bit hash of every applied message id</summary>
    public static long HashOf(Guid messageId) => BitConverter.ToInt64(messageId.ToByteArray(), 0);

    /// <summary>The message that takes one of the producer's numbered messages to its actor</summary>
    public static object WorkFor(Guid messageId, bool hop)
    {
        var bucket = BucketOf(messageId);
        return IsEventSourced(bucket)
            ? new EventActorWork(ActorId(bucket), messageId, hop)
            : new ActorWork(ActorId(bucket), messageId, hop);
    }

    /// <summary>The message one actor sends another as part of handling its own</summary>
    public static object HopFor(Guid messageId)
    {
        var bucket = HopBucketOf(messageId);
        return IsEventSourced(bucket)
            ? new EventActorHop(ActorId(bucket), messageId)
            : new ActorHop(ActorId(bucket), messageId);
    }

    public static string Describe() =>
        $"{Population} actors ({Store}) on {SlotCount} slots, hops {HopShare:0.##}, {Steppers} steppers, " +
        $"{ReminderActors} with reminders, {LongSteppers} long steps of {StepPages} pages x {StepPageMilliseconds}ms" +
        (Stubborn ? " (stubborn)" : "") +
        $", fence {Fenced?.ToString() ?? "default"}";

    public static void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<ChaosActor>();
        opts.Discovery.IncludeType<ChaosEventActor>();
        opts.Discovery.IncludeType<ChaosStepper>();
        opts.Discovery.IncludeType<ChaosReminderActor>();
        opts.Discovery.IncludeType<ChaosLongStepActor>();

        if (Fenced is { } fenced) opts.Durability.FenceExclusiveDatabaseQueueListeners = fenced;

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t =>
            {
                if (Node.Transport == "rabbit")
                {
                    t.UseShardedRabbitQueues(RabbitSlotBaseName, SlotCount, queues =>
                    {
                        if (SingleActiveConsumer == true) queues.SingleActiveConsumer();
                        if (SingleActiveConsumer == false) queues.WithoutSingleActiveConsumer();
                    });
                }
                else
                {
                    t.UseShardedPostgresqlQueues(PostgresSlotBaseName, SlotCount);
                }
            });
        });
    }

    /// <summary>
    ///     Starts the actors that drive themselves, once per run: the marker and the messages are committed together, so
    ///     a producer that is killed and started again does not start them a second time
    /// </summary>
    public static async Task<bool> KickAsync(IDocumentSession session, IMessageContext context, CancellationToken token)
    {
        if (await session.LoadAsync<ActorEntry>(ActorEntry.KickedId, token) != null) return false;

        session.Insert(new ActorEntry
        {
            Id = ActorEntry.KickedId, Kind = "kicked", Node = Node.Incarnation, At = DateTimeOffset.UtcNow
        });

        for (var i = 0; i < Steppers; i++) await context.SendAsync(new KickStepper(StepperId(i)));
        for (var i = 0; i < ReminderActors; i++) await context.SendAsync(new KickReminders(ReminderActorId(i)));
        for (var i = 0; i < LongSteppers; i++) await context.SendAsync(new KickLongStep(LongStepperId(i)));

        return true;
    }
}

// ---- Messages ------------------------------------------------------------------------------------------------

/// <summary>One of the producer's numbered messages, for a document actor</summary>
public record ActorWork([property: SagaIdentity] Guid ActorId, Guid Id, bool Hop = false);

/// <summary>One of the producer's numbered messages, for an event-sourced actor</summary>
public record EventActorWork([property: SagaIdentity] Guid ActorId, Guid Id, bool Hop = false);

/// <summary>What one actor sends a document actor as part of handling its own message. <c>Id</c> is that message's id</summary>
public record ActorHop([property: SagaIdentity] Guid ActorId, Guid Id);

/// <summary>What one actor sends an event-sourced actor as part of handling its own message</summary>
public record EventActorHop([property: SagaIdentity] Guid ActorId, Guid Id);

public record KickStepper([property: SagaIdentity] Guid ActorId);

public record StepperStep([property: SagaIdentity] Guid ActorId, long Number);

public record KickReminders([property: SagaIdentity] Guid ActorId);

// A reminder's message goes to the actor whose reminder it is, so neither of these carries an id
public class ReminderTick;

public record OnceFired(long Number);

public record KickLongStep([property: SagaIdentity] Guid ActorId);

public record RunLongStep([property: SagaIdentity] Guid ActorId, long Run);

// ---- Events of the event-sourced actors ----------------------------------------------------------------------

public record ActorWorkApplied(Guid ActorId, Guid MessageId);

public record ActorHopApplied(Guid ActorId, Guid MessageId);

// ---- The population ------------------------------------------------------------------------------------------

/// <summary>GH-6937. A document actor in Marten that applies numbered work and writes the ledger in its own transaction</summary>
[WolverineIgnore]
[Actor("chaos")]
public class ChaosActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public long Applied { get; set; }
    public long Hash { get; set; }
    public long Hops { get; set; }
    public long HopHash { get; set; }

    public async Task<OutgoingMessages> StartOrHandle(ActorWork work, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;
        Id = work.ActorId;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(work.Id, "work", envelope));
        Applied++;
        Hash ^= ChaosActors.HashOf(work.Id);

        // Through the outbox, in the transaction that saves this actor
        var outgoing = new OutgoingMessages();
        if (work.Hop) outgoing.Add(ChaosActors.HopFor(work.Id));

        // Before the commit, outside its transaction: a run that then loses its version check is counted too
        await ActorLedger.RecordRunAsync("work", work.ActorId, started);
        return outgoing;
    }

    public async Task StartOrHandle(ActorHop hop, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;
        Id = hop.ActorId;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(hop.Id, "hop", envelope));
        Hops++;
        HopHash ^= ChaosActors.HashOf(hop.Id);

        await ActorLedger.RecordRunAsync("hop", hop.ActorId, started);
    }
}

/// <summary>
///     GH-6937. An event-sourced actor in Marten: its handlers return the events, its state is built from them, and the
///     ledger row is written in the session that appends them
/// </summary>
[WolverineIgnore]
[Actor("chaos-es")]
public class ChaosEventActor : EventSourcedActor
{
    public Guid Id { get; set; }
    public long Applied { get; set; }
    public long Hash { get; set; }
    public long Hops { get; set; }
    public long HopHash { get; set; }

    public async Task<(ActorWorkApplied, OutgoingMessages)> StartOrHandle(EventActorWork work, IDocumentSession session,
        Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(work.Id, "work", envelope));

        var outgoing = new OutgoingMessages();
        if (work.Hop) outgoing.Add(ChaosActors.HopFor(work.Id));

        await ActorLedger.RecordRunAsync("work", work.ActorId, started);
        return (new ActorWorkApplied(work.ActorId, work.Id), outgoing);
    }

    public async Task<ActorHopApplied> StartOrHandle(EventActorHop hop, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;
        await Task.Delay(Node.HandlerDelay());

        session.Store(Ledger.Record(hop.Id, "hop", envelope));

        await ActorLedger.RecordRunAsync("hop", hop.ActorId, started);
        return new ActorHopApplied(hop.ActorId, hop.Id);
    }

    public void Apply(ActorWorkApplied e)
    {
        Id = e.ActorId;
        Applied++;
        Hash ^= ChaosActors.HashOf(e.MessageId);
    }

    public void Apply(ActorHopApplied e)
    {
        Id = e.ActorId;
        Hops++;
        HopHash ^= ChaosActors.HashOf(e.MessageId);
    }
}

// ---- Stepped work --------------------------------------------------------------------------------------------

/// <summary>
///     GH-6937. Stepped work: every step is a message the actor sends itself, and the cursor is saved with the step. It
///     steps until the driver stops the producer
/// </summary>
[WolverineIgnore]
[Actor("chaos-stepper")]
public class ChaosStepper : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public bool Started { get; set; }
    public long Cursor { get; set; }
    public bool Finished { get; set; }

    public StepperStep? StartOrHandle(KickStepper kick)
    {
        Id = kick.ActorId;
        if (Started) return null;

        Started = true;
        return new StepperStep(Id, 1);
    }

    public async Task<StepperStep?> Handle(StepperStep step, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;
        await Task.Delay(Node.HandlerDelay());

        // Always in the ledger, so a step that is delivered twice is there twice
        session.Store(ActorEntry.For("step", Id, step.Number, envelope));
        await ActorLedger.RecordRunAsync("step", Id, started);

        // A duplicate, or a step out of turn: recorded above, and never applied or carried on from
        if (step.Number != Cursor + 1) return null;

        Cursor = step.Number;
        if (ChaosActors.Stopping)
        {
            Finished = true;
            return null;
        }

        return new StepperStep(Id, Cursor + 1);
    }
}

// ---- Reminders -----------------------------------------------------------------------------------------------

/// <summary>
///     GH-6937. An interval reminder declared on the type, and a one-time reminder armed by every tick. Once the driver
///     has stopped the producer and every armed one-time reminder has fired, the actor completes, which must delete its
///     interval reminder
/// </summary>
[WolverineIgnore]
[Actor("chaos-reminder")]
[ActorReminder("tick", typeof(ReminderTick), IntervalSeconds = ChaosActors.TickSeconds)]
public class ChaosReminderActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public bool Started { get; set; }
    public long Ticks { get; set; }
    public long Armed { get; set; }

    /// <summary>
    ///     The numbers of the one-time reminders that are armed and have not fired yet. Not a count of firings: one that
    ///     fired twice made up for one that had not fired, and the actor completed with a reminder still out, which the
    ///     ledger then reported as lost. A second firing shows as a second "once" row of its number
    /// </summary>
    public List<long> Outstanding { get; set; } = [];

    public void StartOrHandle(KickReminders kick, IDocumentSession session, Envelope envelope)
    {
        Id = kick.ActorId;
        if (Started) return;

        Started = true;
        session.Store(ActorEntry.For("created", Id, 0, envelope));
    }

    public async Task Handle(ReminderTick tick, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;

        Ticks++;
        session.Store(ActorEntry.For("tick", Id, Ticks, envelope));
        await ActorLedger.RecordRunAsync("tick", Id, started);

        if (ChaosActors.Stopping)
        {
            // Wait for the one-time reminders that are still out; the next tick looks again
            if (Outstanding.Count > 0) return;

            session.Store(ActorEntry.For("retired", Id, Ticks, envelope, extra: Armed));
            MarkCompleted();
            return;
        }

        Armed++;
        Outstanding.Add(Armed);
        session.Store(ActorEntry.For("armed", Id, Armed, envelope));
        ScheduleReminder($"once-{Armed}", new OnceFired(Armed),
            DateTimeOffset.UtcNow.AddMilliseconds(Random.Shared.Next(500, 3000)));
    }

    public async Task Handle(OnceFired fired, IDocumentSession session, Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;

        Outstanding.Remove(fired.Number);
        session.Store(ActorEntry.For("once", Id, fired.Number, envelope));
        await ActorLedger.RecordRunAsync("once", Id, started);
    }
}

// ---- A long-running step -------------------------------------------------------------------------------------

/// <summary>
///     GH-6937. One handler call that runs for seconds, page by page, with a checkpoint per page in a table of its own:
///     the actor's state rolls back with an interrupted step, so the checkpoints cannot live there. A run that is killed,
///     stopped or interrupted starts again on the slot's next owner from the last checkpoint. It runs one step after
///     another until the driver stops the producer
/// </summary>
[WolverineIgnore]
[Actor("chaos-longstep")]
public class ChaosLongStepActor : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public bool Started { get; set; }
    public long Runs { get; set; }
    public bool Finished { get; set; }

    public RunLongStep? StartOrHandle(KickLongStep kick)
    {
        Id = kick.ActorId;
        if (Started) return null;

        Started = true;
        return new RunLongStep(Id, 1);
    }

    public async Task<RunLongStep?> Handle(RunLongStep command, ActorStep step, IDocumentSession session,
        Envelope envelope)
    {
        var started = DateTimeOffset.UtcNow;

        // A run that already finished, delivered again: in the ledger, so it shows as a duplicate, and nothing else
        if (command.Run != Runs + 1)
        {
            session.Store(ActorEntry.For("longstep", Id, command.Run, envelope, extra: -1));
            return null;
        }

        // CHAOS_ACTOR_STUBBORN=1: a step that does not listen, and is still running when the drain gives up on it
        var cancellation = ChaosActors.Stubborn ? CancellationToken.None : step.Cancellation;
        var pages = ChaosActors.StepPages;
        int resumedFrom;

        try
        {
            // Where the last run of this step got to, on whichever node that was
            resumedFrom = await ActorLedger.LastCheckpointAsync(Id, command.Run, cancellation);

            for (var page = resumedFrom + 1; page <= pages; page++)
            {
                cancellation.ThrowIfCancellationRequested();
                await ActorLedger.WorkPageAsync(Id, command.Run, page, cancellation);
                step.Report(page, pages, $"run {command.Run}");
            }
        }
        catch (OperationCanceledException)
        {
            // Interrupted: Wolverine commits nothing, and the slot's next owner runs the message again
            return null;
        }
        finally
        {
            await ActorLedger.RecordRunAsync("longstep", Id, started);
        }

        Runs = command.Run;

        // Extra is the last page already checkpointed when this run of the step began: over zero for one that resumed
        session.Store(ActorEntry.For("longstep", Id, command.Run, envelope, extra: resumedFrom));

        if (ChaosActors.Stopping)
        {
            Finished = true;
            return null;
        }

        return new RunLongStep(Id, Runs + 1);
    }
}
