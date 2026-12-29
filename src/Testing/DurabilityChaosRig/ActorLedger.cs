using System.Data.Common;
using System.Globalization;
using Wolverine;

namespace DurabilityChaosRig;

/// <summary>
///     GH-6937. One row per thing an actor did that is not one of the producer's numbered messages: a step, a reminder
///     tick, a one-time reminder, a finished long step. Written in the actor's own transaction, like
///     <see cref="Processed" />. <see cref="Seq" /> is the step, tick, reminder or run number
/// </summary>
public class ActorEntry
{
    /// <summary>The marker the producer commits with the messages that start the self-driving actors</summary>
    public static readonly Guid KickedId = new("0000c4af-0000-0000-0000-000000000001");

    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public Guid Actor { get; set; }
    public long Seq { get; set; }
    public long Extra { get; set; }
    public string Node { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset At { get; set; }
    public string EnvelopeId { get; set; } = "";

    public static ActorEntry For(string kind, Guid actor, long seq, Envelope envelope, long extra = 0) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        Actor = actor,
        Seq = seq,
        Extra = extra,
        Node = DurabilityChaosRig.Node.Incarnation,
        Attempts = envelope.Attempts,
        At = DateTimeOffset.UtcNow,
        EnvelopeId = envelope.Id.ToString("D")
    };
}

/// <summary>One time an actor's committed work moved from one node to another</summary>
public record Handover(string Fault, string Old, string New, Guid Actor, DateTimeOffset LastOnOld, DateTimeOffset FirstOnNew)
{
    public double Seconds => (FirstOnNew - LastOnOld).TotalSeconds;
}

/// <summary>What the actor checks found. Any count over zero makes the run unclean</summary>
public class ActorFindings
{
    /// <summary>Population actors whose own counts and hashes disagree with the ledger, or with their event stream</summary>
    public long StateMismatches { get; set; }

    /// <summary>
    ///     Event-sourced actors whose stored state lacks exactly the event of the message that started them, and nothing
    ///     else: the finding of the first calm run (2026-12-29). Counted apart from <see cref="StateMismatches" />, and
    ///     held against the run unless <c>CHAOS_ACTOR_ALLOW=starting-event</c> says it is known
    /// </summary>
    public long StartingEventMissing { get; set; }

    /// <summary><c>CHAOS_ACTOR_ALLOW=starting-event</c>: report <see cref="StartingEventMissing" />, and do not hold it against the run</summary>
    public static bool StartingEventAllowed =>
        (Environment.GetEnvironmentVariable("CHAOS_ACTOR_ALLOW") ?? "").Split(',').Contains("starting-event");

    /// <summary>Steps in the ledger twice, out of order or missing, and cursors that disagree with the ledger</summary>
    public long StepProblems { get; set; }

    /// <summary>Reminders that fired twice, ahead of their schedule or after their actor completed, or were left behind</summary>
    public long ReminderProblems { get; set; }

    /// <summary>Long steps finished twice or with checkpoints missing, and work done again past a checkpoint</summary>
    public long LongStepProblems { get; set; }

    /// <summary>Self-driving actors that never started or never reached their end</summary>
    public long Unfinished { get; set; }

    public List<string> Details { get; } = new();

    private readonly Dictionary<string, int> _listed = new();

    /// <summary>At most a dozen lines per kind of problem, unless <paramref name="limit" /> says fewer</summary>
    public void Detail(string kind, string line, int limit = 12)
    {
        var count = _listed[kind] = _listed.GetValueOrDefault(kind) + 1;
        if (count <= limit) Details.Add($"  {kind}: {line}");
        if (count == limit + 1) Details.Add($"  {kind}: ... and more");
    }
}

/// <summary>What was measured. Never part of whether a run is clean</summary>
public class ActorMeasures
{
    public List<Handover> Handovers { get; } = new();

    /// <summary>
    ///     Actors that kept their owner through a fault and waited: a frozen owner that still held its slot's lock when
    ///     it woke up, or an outage of the database, the broker or the network. Old and new owner are the same
    /// </summary>
    public List<Handover> Stalls { get; } = new();

    public List<string> Lines { get; } = new();

    public override string ToString() => string.Join(Environment.NewLine + "    ", Lines);
}

/// <summary>
///     GH-6937. The actor workload's tables that are not Marten documents, its checks and its measurements. Everything
///     here that a node writes is written on a connection of its own, outside the actors' transactions
/// </summary>
public static class ActorLedger
{
    /// <summary>One row per handler run of an actor, whether or not the run's own transaction then committed</summary>
    public static string RunsTable => Db.Table("chaos_actor_runs");

    /// <summary>One row per fault the driver injected: what, at whom, from when to when</summary>
    public static string FaultsTable => Db.Table("chaos_faults");

    /// <summary>One row per time a page of a long step was worked</summary>
    public static string StepWorkTable => Db.Table("chaos_step_work");

    /// <summary>A long step's checkpoints: one row per finished page</summary>
    public static string CheckpointsTable => Db.Table("chaos_step_checkpoints");

    private static string entriesTable => Db.Table("mt_doc_actorentry");

    /// <summary>Called by the driver after the reset, before any node starts</summary>
    public static async Task CreateTablesAsync()
    {
        await using var conn = Db.Open(Db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"create schema if not exists {Node.Schema}; " +
            $"create table if not exists {RunsTable} (kind text not null, actor uuid not null, node text not null, " +
            "started timestamptz not null, ended timestamptz not null); " +
            $"create table if not exists {FaultsTable} (kind text not null, target text not null, " +
            "started timestamptz not null, ended timestamptz not null); " +
            $"create table if not exists {StepWorkTable} (actor uuid not null, run bigint not null, page int not null, " +
            "node text not null, at timestamptz not null); " +
            $"create table if not exists {CheckpointsTable} (actor uuid not null, run bigint not null, page int not null, " +
            "node text not null, at timestamptz not null, primary key (actor, run, page))";
        await cmd.ExecuteNonQueryAsync();
    }

    private static void add(DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    // ---- Written by the nodes --------------------------------------------------------------------------------

    public static async Task RecordRunAsync(string kind, Guid actor, DateTimeOffset started)
    {
        try
        {
            await using var conn = Db.Open(Db.NodeConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"insert into {RunsTable} (kind, actor, node, started, ended) values (@k, @a, @n, @s, @e)";
            add(cmd, "k", kind);
            add(cmd, "a", actor);
            add(cmd, "n", Node.Incarnation);
            add(cmd, "s", started.UtcDateTime);
            add(cmd, "e", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception)
        {
            // A database fault: this run goes uncounted, which only makes the overlap count a lower bound
        }
    }

    /// <summary>The last page of a long step with a checkpoint, 0 for none. Waits out a database fault</summary>
    public static async Task<int> LastCheckpointAsync(Guid actor, long run, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var conn = Db.Open(Db.NodeConnectionString);
                await conn.OpenAsync(token);
                return await lastCheckpointAsync(conn, actor, run, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                await Task.Delay(500, token);
            }
        }
    }

    private static async Task<int> lastCheckpointAsync(DbConnection conn, Guid actor, long run, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select coalesce(max(page), 0) from {CheckpointsTable} where actor = @a and run = @r";
        add(cmd, "a", actor);
        add(cmd, "r", run);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
    }

    /// <summary>
    ///     One page of a long step: the work (a wait, and a row that says it was done), then the page's checkpoint. A
    ///     page that already has a checkpoint is left alone. A database fault is waited out and the page looked at again,
    ///     because a failed write may still have been applied
    /// </summary>
    public static async Task WorkPageAsync(Guid actor, long run, int page, CancellationToken token)
    {
        await Task.Delay(ChaosActors.StepPageMilliseconds, token);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var conn = Db.Open(Db.NodeConnectionString);
                await conn.OpenAsync(token);
                if (await lastCheckpointAsync(conn, actor, run, token) >= page) return;

                foreach (var table in new[] { StepWorkTable, CheckpointsTable })
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"insert into {table} (actor, run, page, node, at) values (@a, @r, @p, @n, @t)" +
                                      (table == CheckpointsTable ? " on conflict do nothing" : "");
                    add(cmd, "a", actor);
                    add(cmd, "r", run);
                    add(cmd, "p", page);
                    add(cmd, "n", Node.Incarnation);
                    add(cmd, "t", DateTime.UtcNow);
                    await cmd.ExecuteNonQueryAsync(token);
                }

                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                await Task.Delay(500, token);
            }
        }
    }

    // ---- Written by the driver -------------------------------------------------------------------------------

    public static async Task RecordFaultAsync(string kind, string target, DateTimeOffset started, DateTimeOffset ended)
    {
        // The fault itself may have been the database going away, so try for a while
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await using var conn = Db.Open(Db.ConnectionString);
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"insert into {FaultsTable} (kind, target, started, ended) values (@k, @t, @s, @e)";
                add(cmd, "k", kind);
                add(cmd, "t", target);
                add(cmd, "s", started.UtcDateTime);
                add(cmd, "e", ended.UtcDateTime);
                await cmd.ExecuteNonQueryAsync();
                return;
            }
            catch (Exception)
            {
                await Task.Delay(1000);
            }
        }
    }

    // ---- Reading ---------------------------------------------------------------------------------------------

    private static async Task<List<T>> rowsAsync<T>(DbConnection conn, string sql, Func<DbDataReader, T> read)
    {
        var rows = new List<T>();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows.Add(read(reader));
        }
        catch (DbException e) when (Db.IsMissingTable(e))
        {
            // Nothing has been written there yet
        }

        return rows;
    }

    private static DateTimeOffset time(DbDataReader reader, int ordinal) => reader.GetFieldValue<DateTimeOffset>(ordinal);

    private record Entry(string Kind, Guid Actor, long Seq, long Extra, string Node, DateTimeOffset At);

    private record Fault(string Kind, string Target, DateTimeOffset Started, DateTimeOffset Ended);

    private record PageRow(Guid Actor, long Run, int Page, string Node, DateTimeOffset At);

    private static Task<List<Entry>> entriesAsync(DbConnection conn) => rowsAsync(conn,
        "select data->>'Kind', (data->>'Actor')::uuid, (data->>'Seq')::bigint, (data->>'Extra')::bigint, data->>'Node', " +
        $"(data->>'At')::timestamptz from {entriesTable} where data->>'Kind' <> 'kicked'",
        r => new Entry(r.GetString(0), r.GetGuid(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), time(r, 5)));

    private static Task<List<Fault>> faultsAsync(DbConnection conn) => rowsAsync(conn,
        $"select kind, target, started, ended from {FaultsTable} order by started",
        r => new Fault(r.GetString(0), r.GetString(1), time(r, 2), time(r, 3)));

    private static Task<List<PageRow>> pagesAsync(DbConnection conn, string table) => rowsAsync(conn,
        $"select actor, run, page, node, at from {table}",
        r => new PageRow(r.GetGuid(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), time(r, 4)));

    /// <summary>Faults that end a process: nothing of that incarnation runs after <see cref="Fault.Ended" /></summary>
    private static bool endsProcess(Fault fault) => fault.Kind is "kill" or "term" or "roll";

    // ---- The checks ------------------------------------------------------------------------------------------

    /// <summary>Everything the actors' ledger is held to. See README.md, "Actors", for what each check means</summary>
    public static async Task<ActorFindings> CheckAsync(DbConnection conn)
    {
        var findings = new ActorFindings();
        var entries = (await entriesAsync(conn)).ToLookup(x => x.Actor);

        await checkPopulationAsync(conn, findings);
        await checkSteppersAsync(conn, findings, entries);
        await checkRemindersAsync(conn, findings, entries);
        await checkLongStepsAsync(conn, findings, entries);

        return findings;
    }

    private record Tally(long Count, long Hash);

    /// <summary>
    ///     Each population actor's applied count and hash, for its own messages and for the hops other actors sent it,
    ///     against the ledger's. A difference means the actor's state and the ledger committed apart, or a message was
    ///     applied twice to one and once to the other. An event-sourced actor's stream is held to the same counts
    /// </summary>
    private static async Task checkPopulationAsync(DbConnection conn, ActorFindings findings)
    {
        var work = new Dictionary<Guid, Tally>();
        var hops = new Dictionary<Guid, Tally>();

        var processed = await rowsAsync(conn,
            $"select distinct (data->>'MessageId')::uuid, data->>'Stage' from {Db.ProcessedTable} " +
            "where data->>'Stage' in ('work', 'hop')",
            r => (MessageId: r.GetGuid(0), Stage: r.GetString(1)));

        foreach (var (messageId, stage) in processed)
        {
            var (tallies, actor) = stage == "work"
                ? (work, ChaosActors.ActorFor(messageId))
                : (hops, ChaosActors.ActorId(ChaosActors.HopBucketOf(messageId)));

            var tally = tallies.GetValueOrDefault(actor) ?? new Tally(0, 0);
            tallies[actor] = new Tally(tally.Count + 1, tally.Hash ^ ChaosActors.HashOf(messageId));
        }

        var states = new Dictionary<Guid, (Tally Work, Tally Hops)>();
        foreach (var table in new[] { "mt_doc_chaosactor", "mt_doc_chaoseventactor" })
        {
            var rows = await rowsAsync(conn,
                "select id, coalesce((data->>'Applied')::bigint, 0), coalesce((data->>'Hash')::bigint, 0), " +
                $"coalesce((data->>'Hops')::bigint, 0), coalesce((data->>'HopHash')::bigint, 0) from {Db.Table(table)}",
                r => (Id: r.GetGuid(0), Work: new Tally(r.GetInt64(1), r.GetInt64(2)),
                    Hops: new Tally(r.GetInt64(3), r.GetInt64(4))));

            foreach (var row in rows) states[row.Id] = (row.Work, row.Hops);
        }

        // The event that started each event-sourced actor's stream, and the message it stands for
        var starting = (await rowsAsync(conn,
                $"select stream_id, type, (data->>'MessageId')::uuid from {Db.Table("mt_events")} where version = 1",
                r => (Stream: r.GetGuid(0), Type: r.GetString(1), MessageId: r.GetGuid(2))))
            .ToDictionary(x => x.Stream);

        var none = new Tally(0, 0);
        foreach (var actor in work.Keys.Union(hops.Keys).Union(states.Keys).Order())
        {
            (Tally Work, Tally Hops) state = states.GetValueOrDefault(actor, (none, none));
            var expectedWork = work.GetValueOrDefault(actor) ?? none;
            var expectedHops = hops.GetValueOrDefault(actor) ?? none;

            // The stored state has everything but the event of the message that started the actor
            if (starting.TryGetValue(actor, out var first))
            {
                var missing = new Tally(1, ChaosActors.HashOf(first.MessageId));
                bool lacksOnlyThat(Tally expected, Tally actual) =>
                    actual.Count == expected.Count - missing.Count && (actual.Hash ^ expected.Hash) == missing.Hash;

                var startedByWork = first.Type.Contains("work_applied");
                if (startedByWork
                        ? lacksOnlyThat(expectedWork, state.Work) && expectedHops == state.Hops
                        : lacksOnlyThat(expectedHops, state.Hops) && expectedWork == state.Work)
                {
                    findings.StartingEventMissing++;
                    findings.Detail("starting event",
                        $"{actor}: the event of the message that started this event-sourced actor ({first.MessageId}, a {(startedByWork ? "numbered message" : "hop")}) is in its stream and not in its stored state; every later event is", limit: 2);
                    continue;
                }
            }

            if (expectedWork != state.Work)
            {
                findings.StateMismatches++;
                findings.Detail("actor state",
                    $"{actor}: the ledger has {expectedWork.Count} applied (hash {expectedWork.Hash}), the actor says {state.Work.Count} (hash {state.Work.Hash})");
            }

            if (expectedHops != state.Hops)
            {
                findings.StateMismatches++;
                findings.Detail("actor state",
                    $"{actor}: the ledger has {expectedHops.Count} hops applied (hash {expectedHops.Hash}), the actor says {state.Hops.Count} (hash {state.Hops.Hash})");
            }
        }

        // An event-sourced actor's stream has one event per applied message, no more and no fewer
        var events = await rowsAsync(conn,
            $"select stream_id, type, count(*) from {Db.Table("mt_events")} group by stream_id, type",
            r => (Stream: r.GetGuid(0), Type: r.GetString(1), Count: r.GetInt64(2)));

        foreach (var stream in events.GroupBy(x => x.Stream))
        {
            var applied = stream.Where(x => x.Type.Contains("work_applied")).Sum(x => x.Count);
            var hopped = stream.Where(x => x.Type.Contains("hop_applied")).Sum(x => x.Count);
            var expectedWork = work.GetValueOrDefault(stream.Key) ?? none;
            var expectedHops = hops.GetValueOrDefault(stream.Key) ?? none;

            if (applied != expectedWork.Count || hopped != expectedHops.Count)
            {
                findings.StateMismatches++;
                findings.Detail("actor stream",
                    $"{stream.Key}: the ledger has {expectedWork.Count} applied and {expectedHops.Count} hops, the stream has {applied} and {hopped} events");
            }
        }
    }

    /// <summary>
    ///     Stepped work: every step exactly once, step n+1 never before step n, the cursor where the ledger ends, and the
    ///     stepper finished once the producer has stopped
    /// </summary>
    private static async Task checkSteppersAsync(DbConnection conn, ActorFindings findings, ILookup<Guid, Entry> entries)
    {
        var states = (await rowsAsync(conn,
                "select id, coalesce((data->>'Cursor')::bigint, 0), coalesce((data->>'Finished')::boolean, false) " +
                $"from {Db.Table("mt_doc_chaosstepper")}",
                r => (Id: r.GetGuid(0), Cursor: r.GetInt64(1), Finished: r.GetBoolean(2))))
            .ToDictionary(x => x.Id);

        for (var i = 0; i < ChaosActors.Steppers; i++)
        {
            var actor = ChaosActors.StepperId(i);
            var steps = entries[actor].Where(x => x.Kind == "step").OrderBy(x => x.At).ThenBy(x => x.Seq).ToArray();

            long last = 0;
            foreach (var step in steps)
            {
                if (step.Seq == last + 1)
                {
                    last = step.Seq;
                    continue;
                }

                findings.StepProblems++;
                findings.Detail("step", step.Seq <= last
                    ? $"stepper {i}: step {step.Seq} is in the ledger again, on {step.Node} at {step.At:HH:mm:ss.fff}, after step {last}"
                    : $"stepper {i}: step {step.Seq} was recorded on {step.Node} at {step.At:HH:mm:ss.fff} straight after step {last}");
                last = Math.Max(last, step.Seq);
            }

            if (!states.TryGetValue(actor, out var state))
            {
                findings.Unfinished++;
                findings.Detail("unfinished", $"stepper {i} ({actor}) never started");
                continue;
            }

            if (state.Cursor != last)
            {
                findings.StepProblems++;
                findings.Detail("step", $"stepper {i}: its cursor is at {state.Cursor}, the ledger ends at step {last}");
            }

            if (!state.Finished)
            {
                findings.Unfinished++;
                findings.Detail("unfinished", $"stepper {i} ({actor}) has not finished, cursor {state.Cursor}");
            }
        }
    }

    /// <summary>
    ///     Reminders: ticks numbered without a gap or a repeat and never ahead of the interval's schedule, every armed
    ///     one-time reminder fired exactly once, nothing fired after the actor completed, and no reminder row left behind
    /// </summary>
    private static async Task checkRemindersAsync(DbConnection conn, ActorFindings findings, ILookup<Guid, Entry> entries)
    {
        if (ChaosActors.ReminderActors == 0) return;

        var left = (await rowsAsync(conn,
                $"select uri, name from {Db.Table("wolverine_actor_reminders")} where alias = 'chaos-reminder'",
                r => (Uri: r.GetString(0), Name: r.GetString(1))))
            .ToLookup(x => x.Uri);

        for (var i = 0; i < ChaosActors.ReminderActors; i++)
        {
            var actor = ChaosActors.ReminderActorId(i);
            var mine = entries[actor].OrderBy(x => x.At).ToArray();
            var created = mine.FirstOrDefault(x => x.Kind == "created");
            var retired = mine.Where(x => x.Kind == "retired").ToArray();

            if (created == null)
            {
                findings.Unfinished++;
                findings.Detail("unfinished", $"reminder actor {i} ({actor}) never started");
                continue;
            }

            // Ticks carry the actor's own count, saved in the transaction that wrote the row
            long last = 0;
            foreach (var tick in mine.Where(x => x.Kind == "tick"))
            {
                if (tick.Seq != last + 1)
                {
                    findings.ReminderProblems++;
                    findings.Detail("reminder",
                        $"reminder actor {i}: tick {tick.Seq} on {tick.Node} at {tick.At:HH:mm:ss.fff} follows tick {last}");
                }

                last = Math.Max(last, tick.Seq);

                // Occurrences are never less than an interval apart, so the nth cannot come before n intervals are up.
                // A second and a half of slack for the reminder poll and the clocks
                var earliest = created.At.AddSeconds(tick.Seq * ChaosActors.TickSeconds - 1.5);
                if (tick.At < earliest)
                {
                    findings.ReminderProblems++;
                    findings.Detail("reminder",
                        $"reminder actor {i}: tick {tick.Seq} fired at {tick.At:HH:mm:ss.fff}, ahead of its schedule ({earliest:HH:mm:ss.fff} at the earliest): the interval reminder fired twice");
                }
            }

            var fired = mine.Where(x => x.Kind == "once").ToLookup(x => x.Seq);
            foreach (var armed in mine.Where(x => x.Kind == "armed"))
            {
                var count = fired[armed.Seq].Count();
                if (count > 1)
                {
                    findings.ReminderProblems++;
                    findings.Detail("reminder",
                        $"reminder actor {i}: one-time reminder {armed.Seq} fired {count} times, on {string.Join(", ", fired[armed.Seq].Select(x => $"{x.Node} at {x.At:HH:mm:ss.fff}"))}");
                }
                else if (count == 0 && retired.Length > 0)
                {
                    findings.ReminderProblems++;
                    findings.Detail("reminder",
                        $"reminder actor {i}: one-time reminder {armed.Seq}, armed at {armed.At:HH:mm:ss.fff}, never fired");
                }
            }

            foreach (var stray in fired.Where(x => mine.All(a => a.Kind != "armed" || a.Seq != x.Key)))
            {
                findings.ReminderProblems++;
                findings.Detail("reminder", $"reminder actor {i}: one-time reminder {stray.Key} fired without being armed");
            }

            if (retired.Length == 0)
            {
                findings.Unfinished++;
                var pending = mine.Count(x => x.Kind == "armed") - fired.Count;
                findings.Detail("unfinished",
                    $"reminder actor {i} ({actor}) has not completed: {last} ticks, the last at {mine.LastOrDefault(x => x.Kind == "tick")?.At:HH:mm:ss.fff}, {pending} one-time reminder(s) still out");
                continue;
            }

            if (retired.Length > 1)
            {
                findings.ReminderProblems++;
                findings.Detail("reminder", $"reminder actor {i} completed {retired.Length} times");
            }

            foreach (var late in mine.Where(x => x.Kind is "tick" or "once" or "armed" && x.At > retired[0].At))
            {
                findings.ReminderProblems++;
                findings.Detail("reminder",
                    $"reminder actor {i}: {late.Kind} {late.Seq} on {late.Node} at {late.At:HH:mm:ss.fff}, after the actor completed at {retired[0].At:HH:mm:ss.fff}");
            }

            foreach (var reminder in left[$"actor://chaos-reminder/{actor}"])
            {
                findings.ReminderProblems++;
                findings.Detail("reminder", $"reminder actor {i} completed, and its reminder '{reminder.Name}' is still stored");
            }
        }
    }

    /// <summary>
    ///     Long steps: every finished run in the ledger exactly once and with all its checkpoints, the actor finished once
    ///     the producer has stopped, and no page worked again after its checkpoint was written unless two live nodes ran
    ///     the step at once (which is measured, not held against the run)
    /// </summary>
    private static async Task checkLongStepsAsync(DbConnection conn, ActorFindings findings, ILookup<Guid, Entry> entries)
    {
        if (ChaosActors.LongSteppers == 0) return;

        var states = (await rowsAsync(conn,
                "select id, coalesce((data->>'Runs')::bigint, 0), coalesce((data->>'Finished')::boolean, false) " +
                $"from {Db.Table("mt_doc_chaoslongstepactor")}",
                r => (Id: r.GetGuid(0), Runs: r.GetInt64(1), Finished: r.GetBoolean(2))))
            .ToDictionary(x => x.Id);

        var checkpoints = (await pagesAsync(conn, CheckpointsTable)).ToLookup(x => (x.Actor, x.Run));
        var pages = ChaosActors.StepPages;

        for (var i = 0; i < ChaosActors.LongSteppers; i++)
        {
            var actor = ChaosActors.LongStepperId(i);
            var finished = entries[actor].Where(x => x.Kind == "longstep").ToLookup(x => x.Seq);

            if (!states.TryGetValue(actor, out var state))
            {
                findings.Unfinished++;
                findings.Detail("unfinished", $"long step actor {i} ({actor}) never started");
                continue;
            }

            foreach (var run in finished.Where(x => x.Count() > 1 || x.Key > state.Runs))
            {
                findings.LongStepProblems++;
                findings.Detail("long step",
                    $"long step actor {i}: run {run.Key} is in the ledger {run.Count()} time(s), on {string.Join(", ", run.Select(x => $"{x.Node} at {x.At:HH:mm:ss.fff}"))}; the actor says it finished {state.Runs} run(s)");
            }

            for (long run = 1; run <= state.Runs; run++)
            {
                if (!finished.Contains(run))
                {
                    findings.LongStepProblems++;
                    findings.Detail("long step", $"long step actor {i}: run {run} finished according to the actor, and is not in the ledger");
                }

                var done = checkpoints[(actor, run)].Select(x => x.Page).Distinct().Count();
                if (done != pages)
                {
                    findings.LongStepProblems++;
                    findings.Detail("long step", $"long step actor {i}: run {run} finished with {done} of {pages} checkpoints");
                }
            }

            if (!state.Finished)
            {
                findings.Unfinished++;
                var at = checkpoints[(actor, state.Runs + 1)].Select(x => x.Page).DefaultIfEmpty(0).Max();
                findings.Detail("unfinished",
                    $"long step actor {i} ({actor}) has not finished: {state.Runs} run(s) done, run {state.Runs + 1} is at checkpoint {at} of {pages}");
            }
        }

        foreach (var repeat in (await repeatedPagesAsync(conn)).Where(x => !x.TwoLiveNodes))
        {
            findings.LongStepProblems++;
            findings.Detail("long step", repeat.Text);
        }
    }

    private record RepeatedPage(bool TwoLiveNodes, string Text);

    /// <summary>
    ///     Pages of a long step worked again after their checkpoint was written. With the node that wrote the checkpoint
    ///     still running at the time, two live nodes ran the step at once: a paused owner that woke up next to the slot's
    ///     new owner, or a step that outlasted the drain. With that node gone, or on the same node, the step's message ran
    ///     where it should not have
    /// </summary>
    private static async Task<List<RepeatedPage>> repeatedPagesAsync(DbConnection conn)
    {
        var repeats = new List<RepeatedPage>();
        var checkpoints = (await pagesAsync(conn, CheckpointsTable)).ToDictionary(x => (x.Actor, x.Run, x.Page));
        var faults = await faultsAsync(conn);

        foreach (var page in (await pagesAsync(conn, StepWorkTable)).GroupBy(x => (x.Actor, x.Run, x.Page)))
        {
            if (!checkpoints.TryGetValue(page.Key, out var checkpoint)) continue;

            // A page's work row is written just before its checkpoint, so work later than the checkpoint was done by
            // another run of the step
            foreach (var work in page.Where(x => x.At > checkpoint.At))
            {
                var gone = faults.Any(f => endsProcess(f) && f.Target == checkpoint.Node && f.Ended <= work.At.AddSeconds(0.5));
                var twoLiveNodes = work.Node != checkpoint.Node && !gone;

                repeats.Add(new RepeatedPage(twoLiveNodes,
                    $"{page.Key.Actor} run {page.Key.Run}: page {page.Key.Page} was worked again on {work.Node} at {work.At:HH:mm:ss.fff}, " +
                    $"after {checkpoint.Node} wrote its checkpoint at {checkpoint.At:HH:mm:ss.fff}" +
                    (twoLiveNodes ? " (both nodes were running)" : gone ? $" ({checkpoint.Node} was gone by then)" : "")));
            }
        }

        return repeats;
    }

    // ---- What is stuck ---------------------------------------------------------------------------------------

    /// <summary>
    ///     For a run that is not clean: the registry rows of actors with unhandled inbox rows, what is left in the slot
    ///     queues, and the reminders still stored
    /// </summary>
    public static async Task<List<string>> StuckAsync(DbConnection conn)
    {
        var lines = new List<string>();

        var waiting = await rowsAsync(conn,
            $"select i.group_id, coalesce(a.status, '(not registered)'), count(*), min(i.status), max(i.attempts) from {Db.Incoming} i " +
            $"left join {Db.Table("wolverine_actors")} a on a.uri = i.group_id " +
            "where i.status <> 'Handled' and i.group_id is not null group by i.group_id, a.status order by count(*) desc limit 15",
            r => $"  stuck actor: {r.GetString(0)} ({r.GetString(1)}) has {r.GetInt64(2)} unhandled inbox row(s), status {r.GetString(3)}, attempts up to {r.GetInt32(4)}");
        lines.AddRange(waiting);

        var queues = await rowsAsync(conn,
            "select table_name from information_schema.tables where table_schema = '" + Node.Schema + "_queues' " +
            $"and table_name like 'wolverine_queue_{ChaosActors.PostgresSlotBaseName}%' order by table_name",
            r => r.GetString(0));

        foreach (var queue in queues)
        {
            var count = await rowsAsync(conn, $"select count(*) from {Node.Schema}_queues.{queue}", r => r.GetInt64(0));
            if (count is [> 0]) lines.Add($"  slot queue: {queue} still holds {count[0]} message(s)");
        }

        var reminders = await rowsAsync(conn,
            $"select uri, name, next_due from {Db.Table("wolverine_actor_reminders")} order by next_due limit 15",
            r => $"  reminder: {r.GetString(0)} '{r.GetString(1)}' due {time(r, 2):HH:mm:ss.fff}");
        lines.AddRange(reminders);

        return lines;
    }

    // ---- The measurements ------------------------------------------------------------------------------------

    /// <summary>
    ///     What the runs and the ledger say about two nodes holding one actor, and about how long actors waited for an
    ///     owner after each kind of fault. Measured and printed, never part of whether a run is clean
    /// </summary>
    public static async Task<ActorMeasures> MeasureAsync(DbConnection conn)
    {
        var measures = new ActorMeasures();
        var faults = await faultsAsync(conn);
        var entries = await entriesAsync(conn);

        measures.Lines.Add(await overlapsAsync(conn));

        // An actor's committed work, in order: the producer's numbered messages for the population, and the steps of
        // the steppers, which need no producer
        var committed = await rowsAsync(conn,
            $"select (data->>'MessageId')::uuid, data->>'Node', (data->>'At')::timestamptz from {Db.ProcessedTable} " +
            "where data->>'Stage' = 'work'",
            r => (Actor: ChaosActors.ActorFor(r.GetGuid(0)), Node: r.GetString(1), At: time(r, 2)));
        committed.AddRange(entries.Where(x => x.Kind == "step").Select(x => (x.Actor, x.Node, x.At)));

        foreach (var actor in committed.GroupBy(x => x.Actor))
        {
            var ordered = actor.OrderBy(x => x.At).ToArray();
            for (var i = 1; i < ordered.Length; i++)
            {
                var (old, next) = (ordered[i - 1], ordered[i]);
                var fault = faultBehind(faults, old.Node, old.At, next.At);

                if (old.Node != next.Node)
                {
                    measures.Handovers.Add(new Handover(fault, old.Node, next.Node, actor.Key, old.At, next.At));
                }
                else if (fault != "rebalance" && (next.At - old.At).TotalSeconds >= 1)
                {
                    // The other way a fault shows: the owner stays the owner, and its actors wait a second or more
                    measures.Stalls.Add(new Handover(fault, old.Node, next.Node, actor.Key, old.At, next.At));
                }
            }
        }

        measures.Lines.Add($"handovers {measures.Handovers.Count}: time without an owner, from an actor's last committed " +
                           "message on the old owner to its first on the next, by what took the old owner away");

        foreach (var kind in measures.Handovers.GroupBy(x => x.Fault).OrderBy(x => order(x.Key)))
        {
            var faultCount = faults.Count(x => x.Kind == kind.Key);
            var behind = kind.Key is "rebalance"
                ? "no fault on the old owner: a slot moved to a node that joined"
                : $"{faultCount} fault(s)";
            measures.Lines.Add($"  {kind.Key,-10} {distribution(kind.Select(x => x.Seconds))} over {behind}; {expected(kind.Key)}");
        }

        measures.Lines.Add($"stalls {measures.Stalls.Count}: an actor that kept its owner through a fault and committed nothing " +
                           "for a second or more, by the fault");

        foreach (var kind in measures.Stalls.GroupBy(x => x.Fault).OrderBy(x => order(x.Key)))
        {
            measures.Lines.Add($"  {kind.Key,-10} {distribution(kind.Select(x => x.Seconds))} over {faults.Count(x => x.Kind == kind.Key)} fault(s)");
        }

        var tickGaps = new List<double>();
        foreach (var actor in entries.Where(x => x.Kind == "tick").GroupBy(x => x.Actor))
        {
            var ticks = actor.OrderBy(x => x.At).ToArray();
            for (var i = 1; i < ticks.Length; i++) tickGaps.Add((ticks[i].At - ticks[i - 1].At).TotalSeconds);
        }

        var once = entries.Count(x => x.Kind == "once");
        measures.Lines.Add($"reminders: {entries.Count(x => x.Kind == "tick")} ticks of the {ChaosActors.TickSeconds}s interval reminder, " +
                           $"between ticks {distribution(tickGaps)}; {once} one-time reminders fired of {entries.Count(x => x.Kind == "armed")} armed");

        var runs = entries.Where(x => x.Kind == "longstep" && x.Extra >= 0).ToArray();
        var work = await pagesAsync(conn, StepWorkTable);
        var movedRuns = work.GroupBy(x => (x.Actor, x.Run)).Count(x => x.Select(p => p.Node).Distinct().Count() > 1);
        var redone = work.GroupBy(x => (x.Actor, x.Run, x.Page)).Sum(x => x.Count() - 1);
        var twoLive = (await repeatedPagesAsync(conn)).Count(x => x.TwoLiveNodes);
        measures.Lines.Add($"long steps: {runs.Length} finished, {runs.Count(x => x.Extra > 0)} of them resumed from a checkpoint, " +
                           $"{movedRuns} worked on more than one node; pages worked twice {redone}, of which past a checkpoint " +
                           $"while two live nodes ran the step {twoLive}");

        var steps = entries.Count(x => x.Kind == "step");
        measures.Lines.Add($"stepped work: {steps} steps by {ChaosActors.Steppers} steppers");

        return measures;
    }

    private static int order(string fault) => fault switch
    {
        "kill" => 0, "term" => 1, "roll" => 2, "pause" => 3, "rebalance" => 9, _ => 5
    };

    /// <summary>
    ///     What took an actor's old owner away between its last message there and its first on the next owner: a fault
    ///     aimed at that node, else an outage of the database, the broker or the network at that time, else nothing but
    ///     the cluster moving the slot to a node that joined
    /// </summary>
    private static string faultBehind(List<Fault> faults, string old, DateTimeOffset lastOnOld, DateTimeOffset firstOnNew)
    {
        // A second of slack: the handler's clock reading is taken before its commit
        bool during(Fault f) => f.Started <= firstOnNew && f.Ended >= lastOnOld.AddSeconds(-1);

        var aimed = faults.FirstOrDefault(f => f.Target == old && during(f));
        if (aimed != null) return aimed.Kind;

        var outage = faults.FirstOrDefault(f => f.Kind is "dbdown" or "brokerdown" or "net" or "refuse" && during(f));
        return outage?.Kind ?? "rebalance";
    }

    private static string expected(string fault)
    {
        var stale = Node.StaleNodeTimeout.TotalSeconds;
        var health = Node.HealthCheckPollingTime.TotalSeconds;
        return fault switch
        {
            "kill" or "pause" =>
                $"expected about {stale + health:0.#}s (StaleNodeTimeout {stale:0.#}s + HealthCheckPollingTime {health:0.#}s)",
            "term" or "roll" => $"expected about {health:0.#}s or less (HealthCheckPollingTime {health:0.#}s)",
            _ => "no expectation"
        };
    }

    private static string distribution(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return "n 0";

        string at(double share) => sorted[Math.Min(sorted.Length - 1, (int)(share * sorted.Length))].ToString("F1", CultureInfo.InvariantCulture);
        return $"n {sorted.Length}, p50 {at(0.5)}s, p95 {at(0.95)}s, max {sorted[^1].ToString("F1", CultureInfo.InvariantCulture)}s";
    }

    /// <summary>
    ///     Handler runs of one actor that began before a run of the same actor on another node had ended: two live copies
    ///     of that actor. Expected to be zero with the fence on, or with a single active consumer on RabbitMQ
    /// </summary>
    private static async Task<string> overlapsAsync(DbConnection conn)
    {
        var runs = await rowsAsync(conn, $"select actor, node, started, ended from {RunsTable}",
            r => (Actor: r.GetGuid(0), Node: r.GetString(1), Started: time(r, 2), Ended: time(r, 3)));

        long overlapping = 0, actors = 0;
        foreach (var actor in runs.GroupBy(x => x.Actor))
        {
            // The latest end seen so far on each node, walking the runs in the order they began
            var latestEnd = new Dictionary<string, DateTimeOffset>();
            long mine = 0;
            foreach (var run in actor.OrderBy(x => x.Started))
            {
                if (latestEnd.Any(x => x.Key != run.Node && x.Value > run.Started)) mine++;
                if (!latestEnd.TryGetValue(run.Node, out var end) || run.Ended > end) latestEnd[run.Node] = run.Ended;
            }

            overlapping += mine;
            if (mine > 0) actors++;
        }

        return $"handler runs {runs.Count}, begun while another node was still running the same actor {overlapping} (actors {actors})";
    }

    /// <summary>One line per handover and per stall: what it was, the fault behind it, who, when and how long</summary>
    public static async Task WriteHandoversAsync(string file, ActorMeasures measures)
    {
        var lines = new List<string> { "what,fault,old_owner,new_owner,actor,last_on_old,first_on_new,seconds" };
        lines.AddRange(measures.Handovers.Select(x => (What: "handover", Row: x))
            .Concat(measures.Stalls.Select(x => (What: "stall", Row: x)))
            .OrderBy(x => x.Row.LastOnOld)
            .Select(x => string.Join(",", x.What, x.Row.Fault, x.Row.Old, x.Row.New, x.Row.Actor,
                x.Row.LastOnOld.ToString("O"), x.Row.FirstOnNew.ToString("O"),
                x.Row.Seconds.ToString("F3", CultureInfo.InvariantCulture))));
        await File.WriteAllLinesAsync(file, lines);
    }
}
