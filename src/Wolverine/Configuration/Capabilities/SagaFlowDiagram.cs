using System.Text;
using JasperFx.Descriptors;

namespace Wolverine.Configuration.Capabilities;

/// <summary>
/// GH-5670. Draws a saga's flow as a Mermaid flowchart from its <see cref="SagaDescriptor" />: each message in, the
/// saga method that handles it, and what that method sends, schedules or (for an event-sourced saga) appends; the
/// <c>NotFound</c> path for a message that finds no saga, or a completed one; and the <c>Compensate</c> methods with
/// their undo messages. Built only from the descriptor, the same metadata CritterWatch draws its saga view from, so
/// the two pictures agree.
/// </summary>
/// <remarks>
/// Only what the methods' signatures, and their declarations, say can be drawn. A message a handler sends through
/// <c>IMessageBus</c>, rather than returning it, is in the method body, so it's drawn only when the method declares it
/// with <c>[Sends]</c> or <c>[Schedules]</c> (GH-6409), and the diagram's legend says so. GH-6408: an actor's recurring
/// reminders declared with <c>[ActorReminder]</c> are drawn from <see cref="SagaDescriptor.Actor" />, scheduled by the
/// methods that start the actor. GH-6409: a reminder a method schedules with <c>ScheduleReminder()</c> is drawn when the
/// method declares it with <c>[Schedules(..., Reminder = "...")]</c>.
/// </remarks>
public static class SagaFlowDiagram
{
    private static readonly string[] RoleOrder = ["Start", "StartOrHandle", "Orchestrate", "NotFound"];

    /// <summary>The Mermaid source of the saga's flow, starting with <c>flowchart TD</c>.</summary>
    public static string ToMermaid(SagaDescriptor saga)
    {
        ArgumentNullException.ThrowIfNull(saga);
        return new Drawing(saga).Draw();
    }

    /// <summary>
    /// Markdown with the saga's name as a heading and its flow in a <c>```mermaid</c> block, ready for a README or the
    /// docs. GitHub, GitLab, Azure DevOps and VitePress (with a Mermaid plugin) render the block as the diagram.
    /// </summary>
    public static string ToMarkdown(SagaDescriptor saga)
    {
        ArgumentNullException.ThrowIfNull(saga);

        var builder = new StringBuilder();
        builder.Append("## ").Append(saga.StateType.Name).Append('\n').Append('\n');
        builder.Append("```mermaid").Append('\n');
        builder.Append(ToMermaid(saga));
        builder.Append("```").Append('\n');
        return builder.ToString();
    }

    private sealed class Drawing
    {
        private readonly SagaDescriptor _saga;
        private readonly StringBuilder _lines = new();
        private readonly Dictionary<string, string> _messageIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _eventIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _scheduled = new(StringComparer.Ordinal);
        private readonly List<string> _messages = [];
        private readonly List<string> _timeouts = [];
        private readonly List<string> _events = [];
        private readonly List<string> _methods = [];
        private readonly List<string> _compensations = [];
        private readonly List<string> _edges = [];
        private bool _usesRunTime;
        private bool _usesDropped;
        private readonly HashSet<string> _replacing = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _reminders = new(StringComparer.Ordinal);
        private readonly List<string> _startingMethods = [];
        private string? _sagaId;
        private bool _hasDeclaredReminders;

        public Drawing(SagaDescriptor saga)
        {
            _saga = saga;
        }

        public string Draw()
        {
            var sagaName = _saga.StateType.Name;
            var ordered = _saga.Messages
                .OrderBy(x => Array.IndexOf(RoleOrder, x.Role.ToString()))
                .ThenBy(x => x.MessageType.Name, StringComparer.Ordinal)
                .ToArray();

            foreach (var role in ordered.Where(x => x.IsTimeout))
            {
                _scheduled.Add(role.MessageType.FullName);
            }

            foreach (var method in ordered.SelectMany(x => x.Methods).Concat(_saga.Compensations.Select(x => x.Method)))
            {
                foreach (var scheduled in method.Scheduled) _scheduled.Add(scheduled.FullName);

                // GH-6409: a reminder a method declares with [Schedules(..., Reminder = "...")]
                foreach (var reminder in method.Reminders)
                {
                    _scheduled.Add(reminder.MessageType.FullName);
                    addReminder(reminder.MessageType.FullName, $"reminder {reminder.Name}");
                }
            }

            // GH-6408: an actor's reminders declared with [ActorReminder] are scheduled messages too
            var declaredReminders = _saga.Actor?.Reminders ?? [];
            foreach (var reminder in declaredReminders)
            {
                _scheduled.Add(reminder.MessageType.FullName);
                addReminder(reminder.MessageType.FullName, describeReminder(reminder));
                _hasDeclaredReminders = true;
            }

            // Every message first, in the order a reader meets them, so the ids are stable
            foreach (var role in ordered) messageId(role.MessageType);

            var sagaBody = new List<string>();

            foreach (var role in ordered)
            {
                var incoming = messageId(role.MessageType);

                // GH-5674: a message the saga drops when it is gone, unless a NotFound answers it. GH-5701: never one that
                // starts the saga, which can't find it missing
                if (role.DiscardedIfSagaMissing && role.Role is not (SagaRole.Start or SagaRole.StartOrHandle) &&
                    role.Methods.All(x => x.Role != SagaRole.NotFound))
                {
                    _usesDropped = true;
                    _edges.Add($"{incoming} -.->|\"no saga, or completed\"| dropped");
                }

                if (role.ReplacesEarlierTimeouts) _replacing.Add(role.MessageType.FullName);

                foreach (var method in methodsOf(role))
                {
                    var id = uniqueId($"{method.Name}_{safe(role.MessageType.Name)}");
                    sagaBody.Add($"{id}[\"{label($"{method.Name}({displayName(role.MessageType)})")}\"]");
                    _methods.Add(id);
                    if (method.Role is SagaRole.Start or SagaRole.StartOrHandle) _startingMethods.Add(id);

                    _edges.Add(method.Role == SagaRole.NotFound
                        ? $"{incoming} -.->|\"no saga, or completed\"| {id}"
                        : $"{incoming} --> {id}");

                    drawOutput(id, method, sagaBody);
                }
            }

            var index = 0;
            foreach (var compensation in _saga.Compensations)
            {
                index++;
                var id = uniqueId($"Compensate_{safe(compensation.FailedMessageType.Name)}_{index}");
                sagaBody.Add(
                    $"{id}[\"{label($"Compensate({displayName(compensation.FailedMessageType)}, {displayName(compensation.ExceptionType)})")}\"]");
                _compensations.Add(id);

                // GH-5672 / GH-5701: a failure edge from each concrete message the method covers, the same types the
                // runtime builds its Fault<T> chains for. No node for an interface, a base type or object. A descriptor
                // from a service older than GH-5672 has no Covers: draw the failed message type itself
                var failed = compensation.Covers.Length > 0 ? compensation.Covers : [compensation.FailedMessageType];
                foreach (var covered in failed)
                {
                    _edges.Add($"{messageId(covered)} -.->|\"fails\"| {id}");
                }

                drawOutput(id, compensation.Method, sagaBody);
            }

            // GH-6408: every actor gets its declared reminders when it is created, so the methods that start it schedule
            // them. An actor with no starting method in the picture schedules them from the actor itself
            foreach (var reminder in declaredReminders.DistinctBy(x => x.MessageType.FullName))
            {
                var target = messageId(reminder.MessageType);
                var sources = _startingMethods.Count > 0 ? _startingMethods : [sagaId()];
                foreach (var source in sources) _edges.Add($"{source} -.->|\"schedules\"| {target}");
            }

            _lines.Append("flowchart TD").Append('\n');
            line($"%% The flow of {sagaName}, drawn by Wolverine from its saga metadata");

            foreach (var message in _messageIds)
            {
                var id = message.Value;
                var name = label(displayNameOf(message.Key));
                if (_scheduled.Contains(message.Key))
                {
                    // GH-5674: a timeout that replaces the earlier ones says so
                    if (_replacing.Contains(message.Key)) name += "<br/>replaces earlier ones";

                    // GH-6408: a reminder declared on the actor type, with how often it repeats
                    if (_reminders.TryGetValue(message.Key, out var reminders))
                    {
                        foreach (var reminder in reminders) name += "<br/>" + label(reminder);
                    }

                    line($"{id}{{{{\"{name}\"}}}}");
                    _timeouts.Add(id);
                }
                else
                {
                    line($"{id}([\"{name}\"])");
                    _messages.Add(id);
                }
            }

            line($"subgraph {sagaId()}[\"{label(sagaName)}\"]");
            foreach (var node in sagaBody) line("    " + node);
            line("end");

            if (_usesDropped) line("dropped[\"logged and dropped\"]");

            if (_usesRunTime)
            {
                line(_saga.IsEventSourced
                    ? "runtime[\"more messages or events, decided at run time\"]"
                    : "runtime[\"more messages, decided at run time\"]");
            }

            foreach (var edge in _edges) line(edge);

            drawLegend();

            line("classDef message fill:#e8f1fb,stroke:#3b78c2,color:#10243e");
            line("classDef timeout fill:#fff4dd,stroke:#c98a00,color:#3d2a00");
            line("classDef event fill:#ffe2c6,stroke:#d9731a,color:#3d1f00");
            line("classDef method fill:#f4f4f4,stroke:#6b6b6b,color:#1c1c1c");
            line("classDef compensate fill:#fde8e8,stroke:#c53030,color:#3d0d0d");
            line("classDef legend fill:#ffffff,stroke:#b0b0b0,color:#333333");
            classes("message", _messages);
            classes("timeout", _timeouts);
            classes("event", _events);
            classes("method", _methods);
            classes("compensate", _compensations);
            line("class legend_text legend");

            return _lines.ToString();
        }

        private void addReminder(string messageType, string description)
        {
            if (!_reminders.TryGetValue(messageType, out var descriptions))
            {
                descriptions = [];
                _reminders[messageType] = descriptions;
            }

            if (!descriptions.Contains(description)) descriptions.Add(description);
        }

        private string sagaId() => _sagaId ??= uniqueId("saga_" + safe(_saga.StateType.Name));

        private IEnumerable<SagaMethodDescriptor> methodsOf(SagaMessageRole role)
        {
            // A descriptor from a service older than GH-5670 has no methods: draw the role and what it publishes
            if (role.Methods.Length > 0) return role.Methods;

            return
            [
                new SagaMethodDescriptor(role.Role switch
                {
                    SagaRole.Start => "Start",
                    SagaRole.StartOrHandle => "StartOrHandle",
                    SagaRole.NotFound => "NotFound",
                    _ => "Handle"
                }, role.Role, role.PublishedTypes.Where(x => x.FullName != _saga.StateType.FullName).ToArray(), [], [])
            ];
        }

        private void drawOutput(string from, SagaMethodDescriptor method, List<string> sagaBody)
        {
            foreach (var message in method.Messages) _edges.Add($"{from} --> {messageId(message)}");
            foreach (var message in method.Scheduled) _edges.Add($"{from} -.->|\"schedules\"| {messageId(message)}");

            foreach (var appended in method.Events)
            {
                if (!_eventIds.TryGetValue(appended.FullName, out var id))
                {
                    id = uniqueId("event_" + safe(appended.Name));
                    _eventIds[appended.FullName] = id;
                    sagaBody.Add($"{id}[/\"{label(displayName(appended))}\"/]");
                    _events.Add(id);
                }

                _edges.Add($"{from} -->|\"appends\"| {id}");
            }

            if (method.ReturnsMoreAtRunTime)
            {
                _usesRunTime = true;
                _edges.Add($"{from} -.-> runtime");
            }
        }

        private void drawLegend()
        {
            var isActor = _saga.Actor is not null;
            var entries = new List<string>
            {
                "Rounded: a message",
                isActor
                    ? "Hexagon: a message scheduled for later, such as a timeout or a reminder"
                    : "Hexagon: a message scheduled for later, such as a timeout",
                "Rectangle: a method of the saga"
            };

            if (_saga.IsEventSourced) entries.Add("Slanted: an event appended to the saga's own stream");

            entries.Add("Dashed: scheduled, a failure, or a message that finds no saga or a completed one");
            if (_saga.Messages.Any(x => x.IsTimeout)) entries.Add("A timeout that finds no saga, or a completed one, is dropped");
            if (_replacing.Count > 0) entries.Add("A timeout that replaces earlier ones drops the superseded one");
            // GH-6409: what a method sends or schedules in its body is drawn only when the method declares it
            entries.Add("Messages a method sends through IMessageBus, rather than returns, are shown only when it declares them with [Sends] or [Schedules]");

            // GH-6408
            if (_hasDeclaredReminders) entries.Add("A reminder declared with [ActorReminder] is scheduled when the actor is created");
            if (isActor) entries.Add("Reminders a method schedules with ScheduleReminder() are shown only when it declares them with [Schedules]");

            line("subgraph legend[\"Legend\"]");
            line($"    legend_text[\"{string.Join("<br/>", entries.Select(label))}\"]");
            line("end");
        }

        private string messageId(TypeDescriptor type)
        {
            if (_messageIds.TryGetValue(type.FullName, out var id)) return id;

            id = uniqueId("msg_" + safe(type.Name));
            _messageIds[type.FullName] = id;
            _displayNames[type.FullName] = displayName(type);
            return id;
        }

        private readonly Dictionary<string, string> _displayNames = new(StringComparer.Ordinal);

        private string displayNameOf(string fullName) => _displayNames[fullName];

        private string uniqueId(string candidate)
        {
            var id = candidate;
            var number = 2;
            while (!_usedIds.Add(id))
            {
                id = $"{candidate}_{number++}";
            }

            return id;
        }

        private void classes(string className, List<string> ids)
        {
            if (ids.Count > 0) line($"class {string.Join(",", ids)} {className}");
        }

        private void line(string text) => _lines.Append("    ").Append(text).Append('\n');
    }

    // GH-6408: "reminder health-check, every minute" or "reminder nightly, cron 0 2 * * *"
    private static string describeReminder(ActorReminderDescriptor reminder)
    {
        // GH-6948: "reminder poll, every 5 minutes, skips missed occurrences"
        var policy = reminder.Policy is { Length: > 0 } p ? $", {p}" : "";
        if (reminder.Interval is { } interval) return $"reminder {reminder.Name}, every {describeInterval(interval)}{policy}";
        if (reminder.Cron is { Length: > 0 } cron) return $"reminder {reminder.Name}, cron {cron}{policy}";
        return $"reminder {reminder.Name}{policy}";
    }

    // 60 seconds reads as "minute", 90 seconds as "1 minute 30 seconds", 2 hours as "2 hours"
    private static string describeInterval(TimeSpan interval)
    {
        var parts = new List<(int Value, string Unit)>();
        if (interval.Days > 0) parts.Add((interval.Days, "day"));
        if (interval.Hours > 0) parts.Add((interval.Hours, "hour"));
        if (interval.Minutes > 0) parts.Add((interval.Minutes, "minute"));
        if (interval.Seconds > 0) parts.Add((interval.Seconds, "second"));
        if (interval.Milliseconds > 0 || parts.Count == 0) parts.Add((interval.Milliseconds, "millisecond"));

        if (parts.Count == 1 && parts[0].Value == 1) return parts[0].Unit;

        return string.Join(" ", parts.Select(x => x.Value == 1 ? $"1 {x.Unit}" : $"{x.Value} {x.Unit}s"));
    }

    // Fault`1 in a type descriptor reads as Fault<ReserveStock>, taken from the full name
    private static string displayName(TypeDescriptor type)
    {
        var tick = type.Name.IndexOf('`');
        if (tick < 0) return type.Name;

        var outer = type.Name[..tick];
        var start = type.FullName.IndexOf("[[", StringComparison.Ordinal);
        if (start < 0) return outer;

        var arguments = new List<string>();
        var depth = 0;
        var current = new StringBuilder();
        for (var i = start + 1; i < type.FullName.Length; i++)
        {
            var c = type.FullName[i];
            if (c == '[')
            {
                depth++;
                if (depth == 1)
                {
                    current.Clear();
                    continue;
                }
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    arguments.Add(shortTypeName(current.ToString()));
                    continue;
                }

                if (depth < 0) break;
            }

            if (depth >= 1) current.Append(c);
        }

        return arguments.Count == 0 ? outer : $"{outer}<{string.Join(", ", arguments)}>";
    }

    // "Ns.Outer+ReserveStock, Assembly, Version=..." reads as ReserveStock
    private static string shortTypeName(string assemblyQualified)
    {
        var name = assemblyQualified.Split(',')[0].Trim();
        var cut = Math.Max(name.LastIndexOf('.'), name.LastIndexOf('+'));
        name = cut >= 0 ? name[(cut + 1)..] : name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string safe(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name) builder.Append(char.IsLetterOrDigit(c) ? c : '_');
        return builder.ToString();
    }

    // Mermaid reads quotes and angle brackets in a label as its own syntax or HTML, so they go in as entity codes
    private static string label(string text)
        => text.Replace("\"", "#quot;").Replace("<", "#lt;").Replace(">", "#gt;");
}
