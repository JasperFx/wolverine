using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     A property the export writes that the published EM Spec schema does not list, and where it goes.
///     The platform's own exports write <c>chapter</c> on a slice and Bobcat's reader reads all three, so
///     they are carried; a strict validation of the file reports exactly these and nothing else.
/// </summary>
/// <param name="Property">The property's name.</param>
/// <param name="On">What it is written on: <c>slice</c> or <c>field</c>.</param>
public sealed record EmSpecSchemaExtension(string Property, string On);

/// <summary>
///     GH-6007: the assembled Event Model in the EM Spec JSON shape — Nebulit's <c>config.json</c>, the format
///     eventmodelers.ai exports and imports and the one published JSON Schema in the Event Modeling space
///     (<see cref="SchemaUrl" />) — so a model that started in code can be opened on a board, and a board's
///     export and a code export can be compared, diffed or re-imported with <c>bobcat import-event-model</c>.
///     One way only: the file is a rendering of the descriptor, never a source of it.
/// </summary>
/// <remarks>
///     <para>
///     Every slice becomes one EM Spec slice with its <c>sliceType</c> from the pattern (Command →
///     <c>STATE_CHANGE</c>, View and Query → <c>STATE_VIEW</c>, Automation → <c>AUTOMATION</c>, Translation →
///     <c>TRANSLATION</c>; a slice with no pattern is written as a state change, as the Mermaid diagram draws it),
///     its domain as the <c>context</c>, its chapter, its status, its aggregates and its actor. The slice's
///     computed <see cref="EventModelSliceDescriptor.Elements" /> become the elements the format has a kind for:
///     the command, the events, the read models, a screen (the slice's declared screen, else a labelled trigger a
///     person can reach) and, on an automation or a translation, the handler as the processor. Handlers of other
///     slices, aggregates, published messages, external systems and hotspots have no element kind, so they are
///     folded away and the <see cref="EventModelSliceDescriptor.Edges" /> through them are collapsed onto the
///     elements on either side; those edges, and the cross-slice <see cref="EventModelDescriptor.Links" />, are the
///     <c>dependencies</c>. An event or a read model that several slices share is one element where it
///     originates (the slice that emits or produces it) and a linked copy (<c>elementCopy</c>, <c>linkedId</c>)
///     everywhere else, which is how the platform writes it and how Bobcat resolves a step to its element.
///     </para>
///     <para>
///     Fields come from the model's <see cref="EventModelDescriptor.Shapes" />: the CLR type is reduced to the
///     format's enum (<c>String</c>, <c>Boolean</c>, <c>Int</c>, <c>Long</c>, <c>Double</c>, <c>Decimal</c>,
///     <c>Date</c>, <c>DateTime</c>, <c>UUID</c>, else <c>Custom</c> with the type's name as its <c>schema</c>
///     and, when the model has a shape for it, its own fields as <c>subfields</c>), the cardinality, the
///     identity, <c>optional</c>, <c>generated</c>, <c>pii</c> and <c>mapping</c> travel as they are, and a field
///     the model marks as a consistency tag is <c>tag: true</c>.
///     </para>
///     <para>
///     Every bound specification is a <c>specifications[]</c> entry (GH-6019): with a <see cref="SpecificationBody" />
///     its given events become <c>given</c> steps, its context read models the <c>context</c>, its act the
///     <c>when</c> step (a command, or a <c>QUERY</c> of a read model), its outcomes the <c>then</c> steps (an event,
///     a read model with its rows as <c>examples</c> and <c>expectEmptyList</c> for none) or <c>expectError</c> with
///     the refusal's reason as <c>errorDescription</c>, and its note the <c>contextNote</c>; every example value rides
///     <c>fields[].example</c>. Without a body it is an entry of the identity alone, with empty steps. What the format
///     has no field for — a clock move, a scheduled run, a caused message, a boundary expectation, the rule, the
///     tenant, the actor — is written as the specification's <c>comments</c> rather than as an invented field.
///     </para>
///     <para>
///     What the format has no place for is not carried: the model's name, provenance (which source claimed a
///     role), hotspots and disagreements, published messages, external system URIs, the boundary query and the
///     tag catalogue, a mapping's source type, field descriptions, Event Model labels (an element is titled by its type's
///     code name, because a board's title is read back as a type name). The published schema is behind the platform's
///     own exports and allows nothing it does not list; the properties written past it are
///     <see cref="SchemaExtensions" />, and nothing else.
///     </para>
/// </remarks>
public static class EventModelEmSpec
{
    /// <summary>Where the EM Spec JSON Schema is published (dilgerma/event-modeling-spec, Draft-07, MIT).</summary>
    public const string SchemaUrl = "https://raw.githubusercontent.com/dilgerma/event-modeling-spec/main/eventmodeling.schema.json";

    /// <summary>
    ///     The properties the export writes that the published schema does not list: <c>chapter</c>,
    ///     <c>description</c> and <c>comments</c> (GH-6052: rules, questions and inferred hints, in the shape a
    ///     specification's <c>comments</c> take) on a slice, <c>tag</c> on a field, <c>context</c>, <c>contextNote</c>,
    ///     <c>expectError</c> and <c>errorDescription</c> on a specification, and the <c>QUERY</c> step type. The
    ///     platform writes them itself (its GWT scenarios carry every one of them) and Bobcat's reader reads them; a
    ///     strict validation of an export fails on exactly these.
    /// </summary>
    public static IReadOnlyList<EmSpecSchemaExtension> SchemaExtensions { get; } =
    [
        new("chapter", "slice"),
        new("description", "slice"),
        new("comments", "slice"),
        new("tag", "field"),
        new("context", "specification"),
        new("contextNote", "specification"),
        new("expectError", "specification"),
        new("errorDescription", "specification"),
        new("type: QUERY", "step")
    ];

    /// <summary>Render <paramref name="model" /> as EM Spec JSON, indented.</summary>
    public static string Render(EventModelDescriptor model)
    {
        var root = new Writer(model).Build();

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    ///     The EM Spec field type for a CLR type, by its name: <c>String</c>, <c>Boolean</c>, <c>Int</c>,
    ///     <c>Long</c>, <c>Double</c>, <c>Decimal</c>, <c>Date</c>, <c>DateTime</c>, <c>UUID</c>, <c>Number</c>, or
    ///     <c>Custom</c> for anything else (a strong-typed identifier, a nested record, an enum).
    /// </summary>
    public static string FieldType(TypeDescriptor type)
    {
        var name = type.Name.TrimEnd('?');
        return name.ToLowerInvariant() switch
        {
            "string" => "String",
            "boolean" or "bool" => "Boolean",
            "int32" or "int" or "int16" or "short" or "byte" or "sbyte" or "uint16" or "ushort" or "uint32" or "uint" or "integer" => "Int",
            "int64" or "long" or "uint64" or "ulong" => "Long",
            "double" or "single" or "float" => "Double",
            "decimal" => "Decimal",
            "number" => "Number",
            "dateonly" or "date" => "Date",
            "datetime" or "datetimeoffset" => "DateTime",
            "guid" or "uuid" => "UUID",
            _ => "Custom"
        };
    }

    /// <summary>The slice type the format gives a pattern; a slice with no pattern is a state change.</summary>
    public static string SliceType(SlicePattern? pattern) => pattern switch
    {
        SlicePattern.View or SlicePattern.Query => "STATE_VIEW",
        SlicePattern.Automation => "AUTOMATION",
        SlicePattern.Translation => "TRANSLATION",
        _ => "STATE_CHANGE"
    };

    private static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>();

    // JsonArray.Add<T>(T) is RequiresUnreferencedCode (it can serialize an arbitrary T); this keeps every
    // append on the JsonNode overload, which is not
    private static void add(JsonArray array, JsonNode node) => array.Add(node);

    private const string Command = "COMMAND";
    private const string Event = "EVENT";
    private const string ReadModel = "READMODEL";
    private const string Screen = "SCREEN";
    private const string Automation = "AUTOMATION";

    /// <summary>One element as the export writes it, with the dependencies gathered onto it afterwards.</summary>
    private sealed class Exported(string id, string originId, string title, string type, JsonObject json)
    {
        public string Id { get; } = id;

        /// <summary>The element this one is a copy of, or itself: a copy and its original count as one dependency.</summary>
        public string OriginId { get; } = originId;

        public string Title { get; } = title;
        public string Type { get; } = type;
        public JsonObject Json { get; } = json;
        public JsonArray Dependencies { get; } = new();
        private readonly HashSet<(string, string)> _written = new();

        public void DependsOn(Exported other, string direction)
        {
            if (!_written.Add((other.OriginId, direction))) return;

            add(Dependencies, new JsonObject
            {
                ["id"] = other.Id,
                ["type"] = direction,
                ["title"] = other.Title,
                ["elementType"] = other.Type
            });
        }
    }

    /// <summary>One slice's elements, kept and dropped, and the edges between them.</summary>
    private sealed class SliceTable(EventModelSliceDescriptor slice)
    {
        public EventModelSliceDescriptor Slice { get; } = slice;
        public Dictionary<string, Exported> Kept { get; } = new(StringComparer.Ordinal);
        public List<EventModelEdge> Edges { get; } = slice.Edges.ToList();

        /// <summary>The kept elements reached from <paramref name="id" /> along edges, through any dropped ones.</summary>
        public IEnumerable<Exported> Successors(string id) => reach(id, true, new HashSet<string>(StringComparer.Ordinal));

        /// <summary>The kept elements that reach <paramref name="id" /> along edges, through any dropped ones.</summary>
        public IEnumerable<Exported> Predecessors(string id) => reach(id, false, new HashSet<string>(StringComparer.Ordinal));

        public IEnumerable<Exported> KeptOrSuccessors(string id) => Kept.TryGetValue(id, out var kept) ? [kept] : Successors(id);

        public IEnumerable<Exported> KeptOrPredecessors(string id) => Kept.TryGetValue(id, out var kept) ? [kept] : Predecessors(id);

        private IEnumerable<Exported> reach(string id, bool forward, HashSet<string> visited)
        {
            if (!visited.Add(id)) yield break;

            foreach (var edge in Edges)
            {
                var next = forward ? (edge.FromId == id ? edge.ToId : null) : (edge.ToId == id ? edge.FromId : null);
                if (next is null) continue;

                if (Kept.TryGetValue(next, out var kept))
                {
                    yield return kept;
                }
                else
                {
                    foreach (var further in reach(next, forward, visited)) yield return further;
                }
            }
        }
    }

    private sealed class Writer
    {
        private readonly EventModelDescriptor _model;

        // Where each shared element originates, keyed "{Kind}/{Name}": the first slice that emits the event,
        // handles the command or produces the read model owns it; everywhere else it is a linked copy
        private readonly Dictionary<string, string> _origins = new(StringComparer.Ordinal);

        private readonly Dictionary<string, SliceTable> _tables = new(StringComparer.Ordinal);

        public Writer(EventModelDescriptor model)
        {
            _model = model;
            indexOrigins();
        }

        public JsonObject Build()
        {
            var slices = new JsonArray();
            var index = 0;
            foreach (var slice in _model.Slices)
            {
                add(slices, writeSlice(slice, index++));
            }

            writeDependencies();

            return new JsonObject { ["slices"] = slices };
        }

        // ---- origins ------------------------------------------------------------------------------

        private void indexOrigins()
        {
            foreach (var slice in _model.Slices)
            {
                if (slice.CommandType is { } command) claim(EventModelElementKind.Command, command, slice);
                foreach (var emitted in slice.EmittedEvents) claim(EventModelElementKind.Event, emitted, slice);
                foreach (var produced in producedReadModels(slice)) claim(EventModelElementKind.ReadModel, produced, slice);
            }

            // An event nothing emits belongs to its first consumer; a read model nothing produces to its first reader
            foreach (var slice in _model.Slices)
            {
                foreach (var consumed in slice.ConsumedEvents) claim(EventModelElementKind.Event, consumed, slice);
                foreach (var read in slice.ReadsFrom) claim(EventModelElementKind.ReadModel, read, slice);
            }
        }

        private void claim(EventModelElementKind kind, TypeDescriptor type, EventModelSliceDescriptor slice)
            => _origins.TryAdd(originKey(kind, type), EventModelElement.IdFor(slice.Name, kind, type.FullName));

        private static string originKey(EventModelElementKind kind, TypeDescriptor type) => $"{kind}/{type.Name}";

        private string? originOf(EventModelElementKind kind, TypeDescriptor type)
            => _origins.TryGetValue(originKey(kind, type), out var id) ? id : null;

        /// <summary>The element id for a type named in a specification step, when the model has one of that kind.</summary>
        private string? originOf(EventModelElementKind kind, string typeName)
            => _origins.TryGetValue($"{kind}/{typeName}", out var id) ? id : null;

        /// <summary>
        ///     The read models a slice produces: its read model types, or when a view names none its projections
        ///     stand in for the document they build.
        /// </summary>
        private static IEnumerable<TypeDescriptor> producedReadModels(EventModelSliceDescriptor slice)
            => slice.ReadModelTypes.Count > 0 ? slice.ReadModelTypes : slice.ProjectionTypes;

        // ---- slices -------------------------------------------------------------------------------

        private JsonObject writeSlice(EventModelSliceDescriptor slice, int index)
        {
            var table = new SliceTable(slice);
            _tables[slice.Name] = table;

            var commands = new JsonArray();
            var consumedEvents = new List<JsonObject>();
            var emittedEvents = new List<JsonObject>();
            var readModels = new JsonArray();
            var screens = new JsonArray();
            var processors = new JsonArray();

            var hasScreen = slice.Elements.Any(x => x.Kind == EventModelElementKind.Screen);
            var screenLabel = humanLabel(slice);
            var aggregates = aggregatesOf(slice);

            foreach (var element in slice.Elements)
            {
                switch (element.Kind)
                {
                    case EventModelElementKind.Command:
                        add(commands, keep(table, element, Command, originOf(EventModelElementKind.Command, element.Type!), json =>
                        {
                            if (aggregates.Count > 0) json["aggregate"] = aggregates[0];
                            if (slice.StartsStream is not null) json["createsAggregate"] = true;
                            if (apiEndpoint(slice) is { } endpoint) json["apiEndpoint"] = endpoint;
                        }));
                        break;

                    case EventModelElementKind.Event:
                        var @event = keep(table, element, Event, originOf(EventModelElementKind.Event, element.Type!), json =>
                        {
                            json["context"] = isExternal(slice, element.Type!) ? "EXTERNAL" : "INTERNAL";
                            var stream = slice.StreamFor(element.Type!)?.Name ?? aggregates.FirstOrDefault();
                            if (stream is not null) json["aggregate"] = stream;
                        });
                        // The events a slice consumes come before the ones it emits, the order a board reads them in
                        (slice.EmittedEvents.Any(x => EventModelSliceDescriptor.SameType(x, element.Type!)) ? emittedEvents : consumedEvents).Add(@event);
                        break;

                    case EventModelElementKind.ReadModel:
                        add(readModels, keep(table, element, ReadModel, originOf(EventModelElementKind.ReadModel, element.Type!)));
                        break;

                    case EventModelElementKind.Projection when slice.ReadModelTypes.Count == 0:
                        add(readModels, keep(table, element, ReadModel, originOf(EventModelElementKind.ReadModel, element.Type!)));
                        break;

                    case EventModelElementKind.Handler when slice.Pattern is SlicePattern.Automation or SlicePattern.Translation:
                        add(processors, keep(table, element, Automation, null));
                        break;

                    case EventModelElementKind.Screen:
                        add(screens, keep(table, element, Screen, null));
                        break;

                    case EventModelElementKind.Trigger when !hasScreen && element.Type is null && screenLabel is not null
                                                            && element.Label == screenLabel:
                        add(screens, keep(table, element, Screen, null));
                        break;
                }
            }

            // The format reads an automation the other way round from the descriptor's graph, which points the command
            // at the handler that processes it: on a board the events and read models feed the processor, the processor
            // issues the command, and the command emits. The consumed event has no edge of its own in the graph either.
            if (processors.Count > 0)
            {
                var processor = table.Kept[processors[0]!["id"]!.GetValue<string>()];
                var command = commands.Count > 0 ? table.Kept[commands[0]!["id"]!.GetValue<string>()] : null;
                table.Edges.Clear();
                foreach (var consumed in consumedEvents) table.Edges.Add(new EventModelEdge(consumed["id"]!.GetValue<string>(), processor.Id));
                foreach (var read in readModels) table.Edges.Add(new EventModelEdge(read!["id"]!.GetValue<string>(), processor.Id));
                if (command is not null) table.Edges.Add(new EventModelEdge(processor.Id, command.Id));
                foreach (var emitted in emittedEvents) table.Edges.Add(new EventModelEdge((command ?? processor).Id, emitted["id"]!.GetValue<string>()));
            }

            var json = new JsonObject
            {
                ["id"] = slice.Name,
                ["index"] = index,
                ["title"] = slice.Name,
                ["status"] = statusOf(slice),
                ["sliceType"] = SliceType(slice.Pattern)
            };

            if (slice.Domain.IsNotEmpty()) json["context"] = slice.Domain;
            // Past the published schema (SchemaExtensions): the platform writes the chapter, Bobcat reads both
            if (slice.Chapter.IsNotEmpty()) json["chapter"] = slice.Chapter;
            if (slice.Description.IsNotEmpty()) json["description"] = slice.Description;

            // GH-6052: the format has no field for a rule, a question or a guess, so they are the slice's comments,
            // in the shape a specification's comments take
            var sliceComments = new JsonArray();
            foreach (var line in EventModelMermaid.ExampleMapComments(slice))
            {
                add(sliceComments, new JsonObject { ["description"] = capitalized(line) });
            }

            if (sliceComments.Count > 0) json["comments"] = sliceComments;

            var events = new JsonArray();
            foreach (var @event in consumedEvents.Concat(emittedEvents)) add(events, @event);

            json["commands"] = commands;
            json["events"] = events;
            json["readmodels"] = readModels;
            json["screens"] = screens;
            json["processors"] = processors;
            json["tables"] = new JsonArray();
            json["specifications"] = writeSpecifications(slice, table);

            if (slice.Actor is { } actor)
            {
                json["actors"] = new JsonArray(new JsonObject
                {
                    ["name"] = actor.Name,
                    ["authRequired"] = actor.RequiredRoles.Count > 0,
                    ["rolesRequired"] = new JsonArray(actor.RequiredRoles.Select(x => (JsonNode)x).ToArray())
                });
            }

            json["aggregates"] = new JsonArray(aggregates.Select(x => (JsonNode)x).ToArray());

            return json;
        }

        private JsonObject keep(SliceTable table, EventModelElement element, string type, string? originId, Action<JsonObject>? more = null)
        {
            var title = titleOf(element);
            var json = new JsonObject
            {
                ["id"] = element.Id,
                ["title"] = title,
                ["type"] = type,
                ["slice"] = table.Slice.Name
            };

            if (table.Slice.Domain.IsNotEmpty()) json["domain"] = table.Slice.Domain;
            if (element.Description.IsNotEmpty()) json["description"] = element.Description;

            json["fields"] = fieldsOf(element.Type);
            more?.Invoke(json);

            var exported = new Exported(element.Id, originId ?? element.Id, title, type, json);
            json["dependencies"] = exported.Dependencies;

            // The platform points every element at itself unless it is a copy of one elsewhere
            json["linkedId"] = originId ?? element.Id;
            json["elementCopy"] = originId is not null && originId != element.Id;

            table.Kept[element.Id] = exported;

            return json;
        }

        /// <summary>
        ///     An element's title on the board: the code's name of its type when the card shows the type's Event Model
        ///     label, else the card's own text. A board reads a title back as a type name (Bobcat's import does), so a
        ///     label written here would come back as a type named in the domain's language.
        /// </summary>
        private static string titleOf(EventModelElement element)
            => element.Type is { Label: { } label } type && !string.IsNullOrWhiteSpace(label) && element.Label == label
                ? type.Name
                : element.Label;

        /// <summary>The aggregates a slice works against, the one it starts first, then its decider model.</summary>
        private static List<string> aggregatesOf(EventModelSliceDescriptor slice)
        {
            var names = new List<string>();
            void add(TypeDescriptor? type)
            {
                if (type is not null && !names.Contains(type.Name, StringComparer.Ordinal)) names.Add(type.Name);
            }

            add(slice.StartsStream);
            foreach (var aggregate in slice.AggregateTypes) add(aggregate);
            add(slice.DeciderModel);
            return names;
        }

        private static string? apiEndpoint(EventModelSliceDescriptor slice)
            => slice.TriggerOrigin is { HttpMethod: { Length: > 0 } method, HttpRoute: { Length: > 0 } route }
                ? $"{method} {route}"
                : null;

        private static bool isExternal(EventModelSliceDescriptor slice, TypeDescriptor @event)
        {
            if (slice.ExternalSystemFor(@event) is not null) return true;

            // A translation's inbound event is the other system's
            return slice.Pattern == SlicePattern.Translation
                   && slice.ConsumedEvents.Any(x => EventModelSliceDescriptor.SameType(x, @event))
                   && slice.ExternalSystems.Any(x => x.Direction == ExternalSystemDirection.Inbound);
        }

        /// <summary>
        ///     The slice's status in the board's vocabulary: a pending example makes it <c>Blocked</c>, examples that
        ///     only document make it <c>Informational</c>, code behind it (the derived or observed rung) makes it
        ///     <c>Done</c>, specifications alone <c>InProgress</c>, a declaration alone <c>Planned</c>.
        /// </summary>
        /// <remarks>
        ///     GH-6706: code behind a slice is what the scaffold counts (<see cref="SliceScaffolder.IsImplemented" />): a
        ///     handler, an endpoint or a projection. A listener and the external system it names claim only the slice's
        ///     edge roles, so a declared translation with its listener wired and no handler is not <c>Done</c>.
        /// </remarks>
        private static string statusOf(EventModelSliceDescriptor slice)
        {
            var bodies = slice.Specifications.Select(x => x.Body).Where(x => x is not null).Select(x => x!).ToList();
            if (bodies.Any(x => x.Status == SpecificationStatus.Pending)) return "Blocked";
            if (bodies.Count > 0 && bodies.All(x => x.Status == SpecificationStatus.Informational)) return "Informational";

            if (SliceScaffolder.IsImplemented(slice)) return "Done";
            if (slice.HasRung(EventModelProvenance.Specified)) return "InProgress";
            return "Planned";
        }

        /// <summary>
        ///     The label to write as the slice's screen: a trigger label on a slice a person triggers, or on one
        ///     received in a way a person can reach (an HTTP route, a message). Never on a schedule or an external
        ///     system's trigger. The same rule as the Mermaid diagram's <c>ui</c> frame.
        /// </summary>
        private static string? humanLabel(EventModelSliceDescriptor slice)
        {
            if (slice.TriggerLabel.IsEmpty()) return null;
            if (slice.IsTriggeredByHuman()) return slice.TriggerLabel;
            return slice.TriggerKind is null || slice.TriggerKind.Value.CanBeHumanTriggered() ? slice.TriggerLabel : null;
        }

        // ---- fields -------------------------------------------------------------------------------

        private JsonArray fieldsOf(TypeDescriptor? type, int depth = 0)
        {
            var fields = new JsonArray();
            if (type is null || _model.ShapeOf(type) is not { } shape) return fields;

            foreach (var field in shape.Fields)
            {
                var kind = FieldType(field.Type);
                var json = new JsonObject
                {
                    ["name"] = field.Name,
                    ["type"] = kind,
                    ["cardinality"] = field.Cardinality == FieldCardinality.Many ? "List" : "Single",
                    ["optional"] = field.Optional,
                    ["idAttribute"] = field.Identity
                };

                if (field.Generated) json["generated"] = true;
                if (field.Pii) json["pii"] = true;
                // Past the published schema (SchemaExtensions): Bobcat reads a tagged field as a DCB tag
                if (field.Tag is not null) json["tag"] = true;
                // The format names the source field only; the source type is not carried
                if (field.Mapping is { } mapping) json["mapping"] = mapping.Field;

                if (kind == "Custom")
                {
                    json["schema"] = field.Type.Name.TrimEnd('?');
                    // A nested record's own fields, when the model has a shape for it; bounded against a cycle
                    if (depth < 4 && !EventModelSliceDescriptor.SameType(field.Type, type) && _model.ShapeOf(field.Type) is not null)
                    {
                        json["subfields"] = fieldsOf(field.Type, depth + 1);
                    }
                }

                add(fields, json);
            }

            return fields;
        }

        /// <summary>The EM Spec type of a named field of a type the model has a shape for, else <c>String</c>.</summary>
        private string fieldTypeOf(TypeDescriptor? type, string field)
        {
            if (type is null || _model.ShapeOf(type) is not { } shape) return "String";
            return shape.Find(field) is { } found ? FieldType(found.Type) : "String";
        }

        // ---- dependencies -------------------------------------------------------------------------

        private void writeDependencies()
        {
            // Within a slice: the computed edges, collapsed through the elements the format has no kind for
            foreach (var table in _tables.Values)
            {
                foreach (var from in table.Kept.Values.ToList())
                {
                    foreach (var to in table.Successors(from.Id))
                    {
                        from.DependsOn(to, "OUTBOUND");
                        to.DependsOn(from, "INBOUND");
                    }
                }
            }

            // Across slices: the computed links. An event consumed or a read model read elsewhere is drawn in the
            // consuming slice as a copy, so the link lands on what the copy feeds, as the platform draws it
            foreach (var link in _model.Links)
            {
                if (!_tables.TryGetValue(link.FromSlice, out var fromTable) || !_tables.TryGetValue(link.ToSlice, out var toTable)) continue;

                var sources = fromTable.KeptOrPredecessors(link.FromElementId).ToList();
                var targets = link.Kind is EventModelLinkKind.EventConsumed or EventModelLinkKind.ReadModelRead
                    ? toTable.Successors(link.ToElementId).ToList()
                    : toTable.KeptOrSuccessors(link.ToElementId).ToList();

                foreach (var source in sources)
                foreach (var target in targets)
                {
                    source.DependsOn(target, "OUTBOUND");
                    target.DependsOn(source, "INBOUND");
                }
            }
        }

        // ---- specifications -----------------------------------------------------------------------

        private JsonArray writeSpecifications(EventModelSliceDescriptor slice, SliceTable table)
        {
            var specifications = new JsonArray();
            if (slice.Specifications.Count == 0) return specifications;

            var linkedId = slice.Elements.FirstOrDefault(x => x.Kind == EventModelElementKind.Command && table.Kept.ContainsKey(x.Id))?.Id
                           ?? table.Kept.Values.FirstOrDefault(x => x.Type == Automation)?.Id
                           ?? table.Kept.Values.FirstOrDefault(x => x.Type == ReadModel)?.Id
                           ?? table.Kept.Values.FirstOrDefault(x => x.Type == Event)?.Id
                           ?? slice.Name;

            foreach (var specification in slice.Specifications)
            {
                var id = $"{slice.Name}/Specification/{specification.Identity}";
                var json = new JsonObject
                {
                    ["id"] = id,
                    ["sliceName"] = slice.Name,
                    ["title"] = specification.Identity,
                    ["linkedId"] = linkedId
                };

                var given = new JsonArray();
                var context = new JsonArray();
                var when = new JsonArray();
                var then = new JsonArray();
                var comments = new JsonArray();

                if (specification.Body is { } body)
                {
                    writeBody(slice, body, id, json, given, context, when, then, comments);
                }
                else if (specification.ClaimedRule is { } claimed)
                {
                    // GH-6052: a specification with no body still says the rule it claims
                    add(comments, new JsonObject { ["description"] = $"Rule: {claimed}" });
                }

                json["given"] = given;
                // Past the published schema (SchemaExtensions): the platform's own GWT shape, which Bobcat reads
                if (context.Count > 0) json["context"] = context;
                json["when"] = when;
                json["then"] = then;
                if (comments.Count > 0) json["comments"] = comments;

                add(specifications, json);
            }

            return specifications;
        }

        private static string capitalized(string line) => line.Length == 0 ? line : char.ToUpperInvariant(line[0]) + line[1..];

        private void writeBody(EventModelSliceDescriptor slice, SpecificationBody body, string specificationId, JsonObject specification,
            JsonArray given, JsonArray context, JsonArray when, JsonArray then, JsonArray comments)
        {
            void comment(string text) => add(comments, new JsonObject { ["description"] = text });

            // The platform's own fields for these (SchemaExtensions); the rest has none and is a comment
            if (body.Note.IsNotEmpty()) specification["contextNote"] = body.Note;
            if (body.Rule.IsNotEmpty()) comment($"Rule: {body.Rule}");
            if (body.Clock.IsNotEmpty()) comment($"Clock: {body.Clock}");
            if (body.Tenant.IsNotEmpty()) comment($"Tenant: {body.Tenant}");
            if (body.Actor.IsNotEmpty()) comment($"Actor: {body.Actor}");

            foreach (var @event in body.GivenEvents)
            {
                add(given, step(specificationId, "given", given.Count, "SPEC_EVENT", EventModelElementKind.Event, @event.Event, @event.Values));
            }

            foreach (var readModel in body.Context)
            {
                var item = step(specificationId, "context", context.Count, "SPEC_READMODEL", EventModelElementKind.ReadModel, readModel.ReadModel, readModel.Values);
                if (readModel.Rows is { Count: > 0 } rows) item["examples"] = rowsOf(rows);
                add(context, item);
            }

            if (body.Act is { } act)
            {
                switch (act.Kind)
                {
                    case SpecificationActKind.MessageReceived:
                    case SpecificationActKind.MessagePublished:
                        add(when, step(specificationId, "when", when.Count, "SPEC_COMMAND", EventModelElementKind.Command, act.Subject ?? slice.CommandType?.Name ?? slice.Name, act.Values));
                        break;

                    case SpecificationActKind.HttpRequest:
                        // The body type when the route takes one, else the slice's command; the route's values are fields too
                        var values = act.Values.Concat(act.RouteValues.Where(x => !act.Values.ContainsKey(x.Key)))
                            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
                        add(when, step(specificationId, "when", when.Count, "SPEC_COMMAND", EventModelElementKind.Command,
                            act.Subject ?? slice.CommandType?.Name ?? $"{act.Method} {act.Route}", values));
                        break;

                    case SpecificationActKind.ReadModelQueried:
                        // The platform's inline query of a read model, a step type the schema lacks (SchemaExtensions)
                        add(when, step(specificationId, "when", when.Count, "QUERY", EventModelElementKind.ReadModel, act.Subject ?? slice.Name, act.Values));
                        break;

                    case SpecificationActKind.ForeignEventReceived:
                        add(when, step(specificationId, "when", when.Count, "SPEC_EVENT", EventModelElementKind.Event, act.Subject ?? slice.Name, act.Values));
                        break;

                    default:
                        // A clock move and a scheduled run have no step type
                        comment($"When: {act}");
                        break;
                }
            }

            foreach (var outcome in body.Outcomes)
            {
                switch (outcome.Kind)
                {
                    case SpecificationOutcomeKind.EventEmitted:
                        add(then, step(specificationId, "then", then.Count, "SPEC_EVENT", EventModelElementKind.Event, outcome.Subject ?? slice.Name, outcome.Values));
                        break;

                    case SpecificationOutcomeKind.ReadModel:
                        var item = step(specificationId, "then", then.Count, "SPEC_READMODEL", EventModelElementKind.ReadModel, outcome.Subject ?? slice.Name, outcome.Values);
                        if (outcome.Rows.Count > 0) item["examples"] = rowsOf(outcome.Rows);
                        if (outcome.Shape == SpecificationReadModelShape.None) item["expectEmptyList"] = true;
                        add(then, item);
                        break;

                    case SpecificationOutcomeKind.Refusal:
                        // The platform's own shape for a refusal (SchemaExtensions); what the reason mentions has no field
                        specification["expectError"] = true;
                        if (outcome.Reason.IsNotEmpty()) specification["errorDescription"] = outcome.Reason;
                        break;

                    case SpecificationOutcomeKind.NothingEmitted:
                        // An empty then is what it says
                        break;

                    default:
                        // A caused message and a boundary expectation have no field
                        comment($"Then: {outcome}");
                        break;
                }
            }
        }

        private JsonObject step(string specificationId, string section, int index, string type, EventModelElementKind? kind,
            string title, IReadOnlyDictionary<string, string> values)
        {
            var json = new JsonObject
            {
                ["id"] = $"{specificationId}/{section}/{index}",
                ["title"] = title,
                ["type"] = type
            };

            TypeDescriptor? typed = null;
            if (kind is { } k && originOf(k, title) is { } origin)
            {
                json["linkedId"] = origin;
                typed = typeNamed(k, title);
            }

            var fields = new JsonArray();
            foreach (var (name, value) in values)
            {
                add(fields, new JsonObject
                {
                    ["name"] = name,
                    ["type"] = fieldTypeOf(typed, name),
                    ["example"] = value
                });
            }

            json["fields"] = fields;
            return json;
        }

        /// <summary>The model's type of that kind with that name, for its shape; null when the model has none.</summary>
        private TypeDescriptor? typeNamed(EventModelElementKind kind, string name)
        {
            foreach (var slice in _model.Slices)
            {
                IEnumerable<TypeDescriptor> candidates = kind switch
                {
                    EventModelElementKind.Command => slice.CommandType is { } c ? new[] { c } : Array.Empty<TypeDescriptor>(),
                    EventModelElementKind.Event => slice.EmittedEvents.Concat(slice.ConsumedEvents),
                    EventModelElementKind.ReadModel => slice.ReadModelTypes.Concat(slice.ReadsFrom).Concat(slice.ProjectionTypes),
                    _ => Array.Empty<TypeDescriptor>()
                };

                if (candidates.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal)) is { } found) return found;
            }

            return null;
        }

        private static JsonArray rowsOf(IReadOnlyList<IReadOnlyDictionary<string, string>> rows)
        {
            var array = new JsonArray();
            foreach (var row in rows)
            {
                var json = new JsonObject();
                foreach (var (name, value) in row) json[name] = value;
                add(array, json);
            }

            return array;
        }
    }
}
