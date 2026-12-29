using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Wolverine.Runtime;

namespace KafkaPerfRig;

/// <summary>
///     GH-6936. The per-message stage split of an actor's (or the saga twin's) message, measured in the rig without any
///     hook in Wolverine. Turned on with <c>RIG_ACTOR_TRACE=1</c>, because listening to the spans costs something: the
///     throughput figures come from runs with it off.
///     <para>
///         How it is measured. Wolverine starts one "executing" span per message in <c>HandlerPipeline.InvokeAsync</c>,
///         after the actor's mailbox handed the message over, and stops it after the message's continuation (the
///         outgoing flush and the inbox row marked handled) finished. The rig listens to Wolverine's
///         <see cref="WolverineTracing.ActivitySource" /> and to Npgsql's own <c>Npgsql</c> source, timestamps every
///         span's start and stop with <see cref="Stopwatch.GetTimestamp" />, and joins them by the span's
///         <c>messaging.message_id</c> tag to the handler's own entry and exit timestamps (T3 and T4), which the handler
///         records against <see cref="Wolverine.Envelope.Id" />. So per message:
///     </para>
///     <list type="bullet">
///         <item><c>to_pipeline</c>: publish (T0) to the executing span's start: the send, the slot's queue or the local
///         shortcut, the listener and the wait in the actor's mailbox</item>
///         <item><c>before_handler</c>: span start to T3: deserialising, the message context, opening the connection and
///         the transaction, and loading the actor (from memory, or from storage for the saga twin and reload)</item>
///         <item><c>handler</c>: T3 to T4</item>
///         <item><c>after_handler</c>: T4 to the span's stop: saving the state, the reminder flush, the commit, keeping
///         the actor in memory, the outgoing flush and marking the inbox row handled. This is the figure group commit
///         (GH-6956) would amortise</item>
///         <item><c>db_after_handler</c>: the sum of the Npgsql spans that started after T4 under this message's span,
///         and <c>statements_after_handler</c> what they were. Npgsql traces commands, and the commit too if it does
///         (the statement summary shows whether it did)</item>
///     </list>
/// </summary>
public static class ActorStageTracer
{
    private const string StartKey = "rig.start";

    private static readonly ConcurrentDictionary<Guid, HandlerMark> _handler = new();
    private static readonly ConcurrentDictionary<Guid, SpanMark> _spans = new();
    private static readonly ConcurrentDictionary<Guid, ConcurrentQueue<DbMark>> _db = new();
    private static ActivityListener? _listener;

    // Read once, before the listener exists: a filter that touched WolverineTracing while its own ActivitySource was being
    // constructed would re-enter its type initializer
    private static string _wolverineSource = "Wolverine";

    public static bool Enabled { get; private set; }

    private readonly record struct HandlerMark(long T0, long T3, long T4, bool Warmup);

    private readonly record struct SpanMark(long Start, long Stop);

    private readonly record struct DbMark(long Start, long Stop, string Statement);

    public static void Start()
    {
        Enabled = true;
        _wolverineSource = WolverineTracing.ActivitySource.Name;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == _wolverineSource || source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => activity.SetCustomProperty(StartKey, Stopwatch.GetTimestamp()),
            ActivityStopped = stopped
        };

        ActivitySource.AddActivityListener(_listener);
    }

    public static void Stop() => _listener?.Dispose();

    /// <summary>Called by the rig's handler with the envelope id and its own timestamps</summary>
    public static void RecordHandler(Guid envelopeId, long t0, long t3, long t4, bool warmup)
    {
        if (!Enabled || envelopeId == Guid.Empty) return;
        _handler[envelopeId] = new HandlerMark(t0, t3, t4, warmup);
    }

    private static void stopped(Activity activity)
    {
        var stop = Stopwatch.GetTimestamp();
        if (activity.GetCustomProperty(StartKey) is not long start) return;

        if (activity.Source.Name == "Npgsql")
        {
            // The message this command ran for: the nearest ancestor that is Wolverine's executing span of a message
            for (var parent = activity.Parent; parent != null; parent = parent.Parent)
            {
                // Only the executing span: a send span carries the same message id, and its commands are the sender's
                if (parent.Source.Name != _wolverineSource || parent.Kind != ActivityKind.Internal) continue;
                if (messageIdOf(parent) is not { } id) continue;

                var statement = summarise(activity);
                _db.GetOrAdd(id, _ => new ConcurrentQueue<DbMark>()).Enqueue(new DbMark(start, stop, statement));
                return;
            }

            return;
        }

        // Only the executing spans (WolverineTracing.StartExecuting starts them as Internal). Sending and receiving spans
        // carry the message id too, but are Producer, Consumer or Client spans
        if (activity.Kind != ActivityKind.Internal) return;
        if (messageIdOf(activity) is not { } messageId) return;
        if (!activity.DisplayName.Contains("Rig", StringComparison.Ordinal)) return;

        _spans[messageId] = new SpanMark(start, stop);
    }

    private static Guid? messageIdOf(Activity activity)
    {
        return activity.GetTagItem(WolverineTracing.MessagingMessageId) switch
        {
            Guid guid => guid,
            string text when Guid.TryParse(text, out var parsed) => parsed,
            _ => null
        };
    }

    // "UPDATE actor_rig.rigcounter" and the like: the verb and the first table, never the parameters
    private static string summarise(Activity activity)
    {
        var text = activity.GetTagItem("db.query.text") as string ?? activity.GetTagItem("db.statement") as string ??
                   activity.DisplayName;
        text = text.Trim();
        if (text.Length == 0) return activity.DisplayName;

        var words = text.Split((char[]?)null, 6, StringSplitOptions.RemoveEmptyEntries);
        var verb = words[0].ToUpperInvariant();
        string? table = null;
        for (var i = 0; i < words.Length - 1; i++)
        {
            var w = words[i].ToUpperInvariant();
            if (w is "INTO" or "UPDATE" or "FROM" or "TABLE")
            {
                table = words[i + 1];
                break;
            }
        }

        if (verb == "UPDATE" && words.Length > 1) table = words[1];
        if (table != null)
        {
            var paren = table.IndexOf('(');
            if (paren > 0) table = table[..paren];
        }

        return table == null ? verb : $"{verb} {table}";
    }

    private static double ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    public static void Dump(string outDir, string label)
    {
        if (!Enabled) return;

        var toPipeline = new List<double>();
        var beforeHandler = new List<double>();
        var handler = new List<double>();
        var afterHandler = new List<double>();
        var dbAfter = new List<double>();
        var dbBefore = new List<double>();
        var span = new List<double>();
        var statementsAfter = new Dictionary<string, int>();
        var statementsBefore = new Dictionary<string, int>();
        var joined = 0;

        foreach (var (id, mark) in _handler)
        {
            if (mark.Warmup) continue;
            if (!_spans.TryGetValue(id, out var s)) continue;
            joined++;

            toPipeline.Add(ms(mark.T0, s.Start));
            beforeHandler.Add(ms(s.Start, mark.T3));
            handler.Add(ms(mark.T3, mark.T4));
            afterHandler.Add(ms(mark.T4, s.Stop));
            span.Add(ms(s.Start, s.Stop));

            double after = 0, before = 0;
            if (_db.TryGetValue(id, out var commands))
            {
                foreach (var c in commands)
                {
                    if (c.Start >= mark.T4)
                    {
                        after += ms(c.Start, c.Stop);
                        statementsAfter[c.Statement] = statementsAfter.GetValueOrDefault(c.Statement) + 1;
                    }
                    else if (c.Start < mark.T3)
                    {
                        before += ms(c.Start, c.Stop);
                        statementsBefore[c.Statement] = statementsBefore.GetValueOrDefault(c.Statement) + 1;
                    }
                }
            }

            dbAfter.Add(after);
            dbBefore.Add(before);
        }

        var summary = new Dictionary<string, object>
        {
            ["handler_marks"] = _handler.Count,
            ["joined_measured"] = joined,
            ["to_pipeline_ms"] = stats(toPipeline),
            ["before_handler_ms"] = stats(beforeHandler),
            ["handler_ms"] = stats(handler),
            ["after_handler_ms"] = stats(afterHandler),
            ["pipeline_span_ms"] = stats(span),
            ["db_before_handler_ms"] = stats(dbBefore),
            ["db_after_handler_ms"] = stats(dbAfter),
            ["statements_before_handler_per_message"] = perMessage(statementsBefore, joined),
            ["statements_after_handler_per_message"] = perMessage(statementsAfter, joined)
        };

        Directory.CreateDirectory(outDir);
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(outDir, $"{label}-stage-split.json"), json);
        Console.WriteLine($"[rig] {label} stage split:");
        Console.WriteLine(json);
    }

    private static Dictionary<string, double> perMessage(Dictionary<string, int> counts, int messages) =>
        counts.OrderByDescending(x => x.Value)
            .ToDictionary(x => x.Key, x => messages == 0 ? 0 : Math.Round(x.Value / (double)messages, 3));

    private static Dictionary<string, double> stats(List<double> values)
    {
        if (values.Count == 0) return new Dictionary<string, double> { ["count"] = 0 };
        var sorted = values.OrderBy(x => x).ToArray();

        double at(double p) =>
            Math.Round(sorted[Math.Clamp((int)Math.Ceiling(p / 100.0 * sorted.Length) - 1, 0, sorted.Length - 1)], 3);

        return new Dictionary<string, double>
        {
            ["count"] = sorted.Length,
            ["mean"] = Math.Round(sorted.Average(), 3),
            ["p50"] = at(50),
            ["p95"] = at(95),
            ["p99"] = at(99),
            ["max"] = Math.Round(sorted[^1], 3)
        };
    }
}
