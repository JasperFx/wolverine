using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Spectre.Console;

namespace Wolverine.Configuration.EventModeling;

/// <summary>What <see cref="EventModelReport" /> shows of a model.</summary>
/// <param name="Chapter">Only slices in this chapter.</param>
/// <param name="Domain">Only slices in this domain.</param>
/// <param name="HotspotsOnly">Only slices with an open question on them.</param>
public sealed record EventModelReportFilter(string? Chapter = null, string? Domain = null, bool HotspotsOnly = false)
{
    /// <summary>The slices of <paramref name="model" /> this filter keeps, in the model's order.</summary>
    public IEnumerable<EventModelSliceDescriptor> Apply(EventModelDescriptor model)
        => model.Slices
            .Where(x => Chapter is null || string.Equals(x.Chapter, Chapter, StringComparison.OrdinalIgnoreCase))
            .Where(x => Domain is null || string.Equals(x.Domain, Domain, StringComparison.OrdinalIgnoreCase))
            // GH-6486: the same open items the report prints under the slice, so a pattern violation or a field
            // from nowhere keeps a slice too, though neither is in Hotspots
            .Where(x => !HotspotsOnly || EventModelReport.HotspotsOf(x, model).Count > 0);
}

/// <summary>
///     GH-4917. An assembled Event Model as a person reads it: domain, then chapter, then each slice with its
///     trigger, command, aggregate and why, the events it emits, what it publishes, reads and produces, the
///     code behind it, its specifications and its hotspots. As a Spectre.Console tree in a terminal, and as
///     plain indented text — no tree glyphs, no colour — to paste into an issue or a pull request.
/// </summary>
public static class EventModelReport
{
    private const string NoDomain = "(no domain)";
    private const string NoChapter = "(no chapter)";

    /// <summary>GH-6682. The heading of the report's section on each message's delivery guarantee and ordering.</summary>
    internal const string MessagesHeading = "Messages (delivery and ordering: declared, then as built)";

    /// <summary>
    ///     GH-6488. What the report says above its summary when the caller read no specification assembly, as
    ///     <c>describe-event-model</c> without <c>--specs</c>. A slice can still carry the specifications its
    ///     declaration links with <c>LinksToSpecification</c>, so the report is not empty of them: it counts only those.
    /// </summary>
    internal const string NoSpecificationAssemblies =
        "No specification assemblies were read, so Specified and UnclaimedRule count only the specifications declared in the model. Pass --specs <built spec assembly> to link the others.";

    /// <summary>One slice, as the lines the report shows for it.</summary>
    public sealed record SliceReport(string Domain, string Chapter, string Heading, IReadOnlyList<string> Facts,
        IReadOnlyList<string> Hotspots, bool Implemented, bool Specified);

    public static IReadOnlyList<SliceReport> Slices(EventModelDescriptor model, EventModelReportFilter? filter = null)
    {
        filter ??= new EventModelReportFilter();
        return filter.Apply(model)
            .Select(slice => describe(slice, model))
            .OrderBy(x => x.Domain == NoDomain).ThenBy(x => x.Domain, StringComparer.Ordinal)
            .ThenBy(x => x.Chapter == NoChapter).ThenBy(x => x.Chapter, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     The model as plain indented text, for a terminal that is not one.
    /// </summary>
    public static string Plain(EventModelDescriptor model, EventModelReportFilter? filter = null)
        => Plain(model, true, filter);

    /// <summary>
    ///     The model as plain indented text, for a terminal that is not one. GH-6488: pass
    ///     <c>specificationAssembliesRead: false</c> when no specification was linked from a specification assembly,
    ///     and the report says so above its summary and heads the Specified column "Specified (declared links only)".
    ///     A separate overload so the 7.0 <c>(model, filter)</c> signature keeps binary compatibility.
    /// </summary>
    public static string Plain(EventModelDescriptor model, bool specificationAssembliesRead, EventModelReportFilter? filter = null)
    {
        var slices = Slices(model, filter);
        var writer = new StringWriter();
        writer.WriteLine($"Event Model '{model.Name}': {slices.Count} slice(s)");

        foreach (var domain in slices.GroupBy(x => x.Domain))
        {
            writer.WriteLine();
            writer.WriteLine(domain.Key);
            foreach (var chapter in domain.GroupBy(x => x.Chapter))
            {
                writer.WriteLine($"  {chapter.Key}");
                foreach (var slice in chapter)
                {
                    writer.WriteLine($"    {slice.Heading}");
                    foreach (var fact in slice.Facts) writer.WriteLine($"      {fact}");
                    foreach (var hotspot in slice.Hotspots) writer.WriteLine($"      ! {hotspot}");
                }
            }
        }

        foreach (var hotspot in model.Hotspots)
        {
            writer.WriteLine();
            writer.WriteLine($"! {hotspot.Origin}: {hotspot.Text}");
        }

        // GH-6682 (jasperfx#1438): each message's declared delivery, what the configuration delivers as built, and the
        // endpoints observed. A disagreement between the two is on the model's hotspots above
        var messages = EventModelDelivery.Describe(model).ToList();
        if (messages.Count > 0)
        {
            writer.WriteLine();
            writer.WriteLine(MessagesHeading);
            foreach (var line in messages) writer.WriteLine($"  {line}");
        }

        writer.WriteLine();
        if (!specificationAssembliesRead)
        {
            writer.WriteLine(NoSpecificationAssemblies);
            writer.WriteLine();
        }

        foreach (var line in summary(slices, specificationAssembliesRead)) writer.WriteLine(line);
        return writer.ToString();
    }

    /// <summary>
    ///     The model as a Spectre.Console tree and a summary table, for a terminal.
    /// </summary>
    public static void Write(IAnsiConsole console, EventModelDescriptor model, EventModelReportFilter? filter = null)
        => Write(console, model, true, filter);

    /// <summary>
    ///     The model as a Spectre.Console tree and a summary table, for a terminal. <c>specificationAssembliesRead</c>
    ///     as for <see cref="Plain(EventModelDescriptor, bool, EventModelReportFilter?)" />.
    /// </summary>
    public static void Write(IAnsiConsole console, EventModelDescriptor model, bool specificationAssembliesRead, EventModelReportFilter? filter = null)
    {
        var slices = Slices(model, filter);
        var tree = new Tree($"[bold]Event Model '{Markup.Escape(model.Name)}'[/]: {slices.Count} slice(s)");

        foreach (var domain in slices.GroupBy(x => x.Domain))
        {
            var domainNode = tree.AddNode($"[bold blue]{Markup.Escape(domain.Key)}[/]");
            foreach (var chapter in domain.GroupBy(x => x.Chapter))
            {
                var chapterNode = domainNode.AddNode($"[bold]{Markup.Escape(chapter.Key)}[/]");
                foreach (var slice in chapter)
                {
                    var colour = slice.Hotspots.Count > 0 ? "yellow" : slice.Implemented ? "green" : "grey";
                    var node = chapterNode.AddNode($"[{colour}]{Markup.Escape(slice.Heading)}[/]");
                    foreach (var fact in slice.Facts) node.AddNode(Markup.Escape(fact));
                    foreach (var hotspot in slice.Hotspots) node.AddNode($"[yellow]⚠ {Markup.Escape(hotspot)}[/]");
                }
            }
        }

        foreach (var hotspot in model.Hotspots)
        {
            tree.AddNode($"[yellow]⚠ {Markup.Escape(hotspot.Origin.ToString())}: {Markup.Escape(hotspot.Text)}[/]");
        }

        // GH-6682: each message's delivery, declared and as built
        if (model.Messages is { Count: > 0 } declared)
        {
            var messagesNode = tree.AddNode($"[bold]{MessagesHeading}[/]");
            foreach (var message in declared.OrderBy(x => x.MessageType.Name, StringComparer.Ordinal))
            {
                var lines = message.Describe();
                var node = messagesNode.AddNode(Markup.Escape(lines[0]));
                foreach (var line in lines.Skip(1)) node.AddNode(Markup.Escape(line));
            }
        }

        console.Write(tree);
        console.WriteLine();

        if (!specificationAssembliesRead)
        {
            console.WriteLine(NoSpecificationAssemblies);
            console.WriteLine();
        }

        var table = new Table().AddColumns("Chapter", "Slices", "Implemented", specifiedColumn(specificationAssembliesRead), "Hotspots");
        foreach (var chapter in slices.GroupBy(x => x.Chapter))
        {
            table.AddRow(Markup.Escape(chapter.Key), chapter.Count().ToString(), chapter.Count(x => x.Implemented).ToString(),
                chapter.Count(x => x.Specified).ToString(), chapter.Sum(x => x.Hotspots.Count).ToString());
        }

        console.Write(table);
    }

    // GH-6488: without a spec assembly only the declared links can be counted, and the column says so
    private static string specifiedColumn(bool specificationAssembliesRead)
        => specificationAssembliesRead ? "Specified" : "Specified (declared links only)";

    private static IEnumerable<string> summary(IReadOnlyList<SliceReport> slices, bool specificationAssembliesRead)
    {
        yield return $"Chapter | Slices | Implemented | {specifiedColumn(specificationAssembliesRead)} | Hotspots";
        foreach (var chapter in slices.GroupBy(x => x.Chapter))
        {
            yield return $"{chapter.Key} | {chapter.Count()} | {chapter.Count(x => x.Implemented)} | {chapter.Count(x => x.Specified)} | {chapter.Sum(x => x.Hotspots.Count)}";
        }
    }

    private static SliceReport describe(EventModelSliceDescriptor slice, EventModelDescriptor model)
    {
        var heading = slice.Name;
        if (slice.Pattern is { } pattern) heading += $"  [{pattern}]";
        // jasperfx#1007: a merged slice keeps WHO triggers it (a declared Human) apart from HOW the code
        // receives it (Http, MessageHandler, Grpc), so say both: "Human via Http"
        var kind = slice.TriggeredBy is { } who && who != slice.TriggerKind && slice.TriggerKind is { } how
            ? $"{who} via {how}"
            : (slice.TriggerKind ?? slice.TriggeredBy)?.ToString();
        var trigger = string.Join(" ", new[] { kind, slice.TriggerLabel is { Length: > 0 } label ? $"\"{label}\"" : null }
            .OfType<string>());
        if (trigger.Length > 0) heading += $"  <- {trigger}";
        if (slice.Provenance is { } provenance) heading += $"  ({provenance.ToString().ToLowerInvariant()})";

        var facts = new List<string>();
        // GH-6005 (jasperfx#1298): the prose first, then who, then when
        if (slice.Description is { Length: > 0 } description) facts.Add($"description: {description}");
        if (slice.Actor is { } actor) facts.Add($"actor: {actor}");
        if (slice.Schedule is { } schedule) facts.Add($"schedule: {schedule}");
        if (slice.Screen is { Length: > 0 } screen) facts.Add($"screen: {screen}");
        if (slice.CommandType is { } command) facts.Add($"command: {command.Name}");
        // 7.2 rehearsal, F5 (jasperfx#1430): StartsOrAppendsTo<T>() starts the stream only when it is missing
        if (slice.StartsStream is { } started)
        {
            facts.Add(slice.StartsOrAppends ? $"starts or appends to: the {started.Name} stream" : $"starts: the {started.Name} stream");
        }

        // jasperfx#1115: a slice can declare the decider beside the stream it starts (or the aggregate it
        // is Against), and JasperFx 2.100 keeps both, so say both rather than only "starts:"
        if (slice.StartsStream is not null && slice.DeciderModel is { } decider
            && slice.AggregateDeclaration != AggregateDeclaration.DeciderModel)
        {
            facts.Add($"decider: {decider.Name} (DCB)");
        }

        var aggregates = names(slice.AggregateTypes);
        switch (slice.AggregateDeclaration)
        {
            case AggregateDeclaration.Default:
                facts.Add($"aggregate: {aggregates} (the chapter's ForAggregate default)");
                break;
            case AggregateDeclaration.None:
                facts.Add("aggregate: none, declared with NoAggregate()");
                break;
            case AggregateDeclaration.DeciderModel:
                facts.Add($"decider: {slice.DeciderModel?.Name ?? "?"} (DCB)");
                break;
            default:
                if (slice.AggregateTypes.Count > 0) facts.Add($"aggregate: {aggregates}");
                break;
        }

        if (slice.ConsumedEvents.Count > 0) facts.Add($"on: {names(slice.ConsumedEvents)}");
        foreach (var external in slice.ExternalEvents) facts.Add($"external event: {external.Event.Name} from {external.ExternalSystem}");
        if (slice.EmittedEvents.Count > 0) facts.Add($"emits: {names(slice.EmittedEvents)}");

        // GH-6005 (jasperfx#1297): the consistency boundary, as the dcb.events per-command table reads --
        // what the command reads and by which tag, the tags its events carry, and the query the reads imply
        if (slice.EventTags.Count > 0)
        {
            facts.Add($"tags: {string.Join("; ", slice.EventTags.Select(x => $"{x.Event.Name} [{string.Join(", ", x.Tags)}]"))}");
        }

        if (slice.Reads.Count > 0)
        {
            // GH-6728 (jasperfx#1445): the read's own line, which names the events a narrowed read selects
            // ("reads [RoomAdded, RoomBooked]") or, when only the code says, the events it folds ("folds [...]")
            facts.Add($"boundary reads: {string.Join("; ", slice.Reads.Select(x => x.ToString()))}");
            // GH-6372: per tag, only the events that can carry the tag
            var query = EventModelBoundaryQueries.For(model, slice);
            if (!query.IsEmpty)
            {
                facts.Add($"boundary query: {string.Join("; ", query.Terms.Select(x => $"{x.Tag}: {(x.EventTypes.Count == 0 ? "(no event types)" : names(x.EventTypes))}"))}");
            }
        }

        if (slice.UntaggedProjections.Count > 0) facts.Add($"untagged: {names(slice.UntaggedProjections)}");
        if (slice.RejectionReasons.Count > 0) facts.Add($"refuses: {string.Join("; ", slice.RejectionReasons.Select(x => $"\"{x}\""))}");

        if (slice.PublishedMessages.Count > 0) facts.Add($"publishes: {names(slice.PublishedMessages)}");
        // The key a read is loaded by, when the model declares one (JasperFx 3.27, Reads<Inventories, AddItem>(x => x.ProductId)):
        // "reads: Inventories by ProductId" (the Wolverine 7.2 release rehearsal, F13)
        if (slice.ReadsFrom.Count > 0)
        {
            facts.Add($"reads: {string.Join(", ", slice.ReadsFrom.Select(x => slice.ReadKeyFor(x) is { Length: > 0 } key ? $"{x.Name} by {key}" : x.Name))}");
        }
        if (slice.ReadModelTypes.Count > 0) facts.Add($"produces: {names(slice.ReadModelTypes)}");
        foreach (var external in slice.ExternalSystems) facts.Add($"external: {external.Name} ({external.Direction})");

        // The user's class and method, so the reader can go straight to the code. GH-6372: a View is
        // implemented by the projections that build its read model, which have no handler method
        var projections = ProjectedBy(slice);
        facts.Add(slice.HandlerType is { } handler
            ? $"handled by: {handler.Name}{(slice.HandlerMethod is { Length: > 0 } method ? "." + method : "")}"
            : projections.Count > 0
                ? $"handled by: {names(projections)} ({(projections.Count == 1 ? "projection" : "projections")})"
                : "handled by: nothing yet");
        foreach (var spec in slice.Specifications)
        {
            facts.Add($"spec: {spec.Identity}");

            // GH-6019 (jasperfx#1300): the example the specification states, when its manifest or its
            // declaration carries one. A spec with no body is the one line above, as it always was.
            foreach (var step in steps(spec.Body)) facts.Add($"  {step}");
        }

        // GH-6047 (jasperfx#1307): Example Mapping's middle layer -- each rule over the specifications that claim
        // it, the examples that claim none, the split signal and the open questions
        var map = slice.ExampleMap;
        foreach (var rule in map.Rules)
        {
            var marks = new List<string>();
            if (!rule.Declared) marks.Add("not declared");
            if (!rule.HasExamples) marks.Add("no examples");
            facts.Add($"rule: {rule.Text}{(marks.Count == 0 ? "" : $"  ({string.Join(", ", marks)})")}");
            foreach (var claimed in rule.Specifications) facts.Add($"  example: {claimed}");
        }

        if (map.Rules.Count > 0 && map.SpecificationsWithoutRule.Count > 0)
        {
            facts.Add($"examples with no rule: {string.Join(", ", map.SpecificationsWithoutRule)}");
        }

        if (map.IsSplitCandidate) facts.Add($"split?: {map.Rules.Count} rules, a candidate to split into more than one slice");
        foreach (var question in map.Questions) facts.Add($"question: {question}");

        // GH-6005 (jasperfx#1299): the fields of what the slice takes in, puts out and produces, when the
        // model carries their shapes
        foreach (var type in new[] { slice.CommandType }.OfType<TypeDescriptor>()
                     .Concat(slice.EmittedEvents).Concat(slice.ReadModelTypes))
        {
            if (model.ShapeOf(type) is { Fields.Count: > 0 } shape)
            {
                facts.Add($"fields of {type.Name}: {string.Join(", ", shape.Fields.Select(field))}");
            }
        }

        // A question is a Prose hotspot said as one
        var hotspots = HotspotsOf(slice, model)
            .Select(x => $"{(x.IsQuestion ? "Question" : x.Origin.ToString())}: {x.Text}").ToList();
        return new SliceReport(slice.Domain is { Length: > 0 } domain ? domain : NoDomain,
            slice.Chapter is { Length: > 0 } chapter ? chapter : NoChapter, heading, facts, hotspots,
            slice.HandlerType is not null || projections.Count > 0, slice.Specifications.Count > 0);
    }

    /// <summary>
    ///     GH-6486. Everything still open on <paramref name="slice" />: the report prints these under the slice,
    ///     colours the slice by them and counts them in the summary, and <c>--hotspots-only</c> keeps the slice for
    ///     them. Besides the stored <see cref="EventModelSliceDescriptor.Hotspots" />, they are what JasperFx computes
    ///     on every read rather than keeps there:
    ///     <list type="bullet">
    ///         <item>
    ///             the slice's pattern violations, such as a Query that writes (GH-4975, jasperfx#1003);
    ///         </item>
    ///         <item>
    ///             its rule findings and inferred hints (GH-6047, jasperfx#1307 and #1308);
    ///         </item>
    ///         <item>
    ///             the fields of its views and emitted events that come from nowhere the model can see (jasperfx#1299).
    ///             Only the model carries the shapes, so the model computes those.
    ///         </item>
    ///         <item>
    ///             GH-6728 (jasperfx#1445): its boundary disagreements, where the events a read declares with
    ///             <c>.Of&lt;...&gt;()</c> differ from the events the code's boundary model folds.
    ///         </item>
    ///     </list>
    /// </summary>
    internal static IReadOnlyList<HotspotDescriptor> HotspotsOf(EventModelSliceDescriptor slice, EventModelDescriptor model)
        => slice.Hotspots.Concat(slice.PatternViolations).Concat(slice.RuleHotspots).Concat(slice.InferredHintHotspots)
            .Concat(slice.BoundaryDisagreements.Where(x => !slice.Hotspots.Any(h => string.Equals(h.Text, x.Text, StringComparison.Ordinal))))
            .Concat(model.IncompleteInformationFor(slice)).ToList();

    /// <summary>
    ///     GH-6372. The projections that implement a <see cref="SlicePattern.View" /> slice: its
    ///     <see cref="EventModelSliceDescriptor.ProjectionTypes" />, which the store's projection source and
    ///     <see cref="EventModelProjections.WithRegisteredProjections" /> fill from the registered projections, and a
    ///     declaration's <c>Projects&lt;T&gt;()</c>. Empty for any other pattern, where a projection consumes the
    ///     slice's events rather than implementing it.
    /// </summary>
    public static IReadOnlyList<TypeDescriptor> ProjectedBy(EventModelSliceDescriptor slice)
        => slice.Pattern == SlicePattern.View ? slice.ProjectionTypes : Array.Empty<TypeDescriptor>();

    private static string names(IReadOnlyList<TypeDescriptor> types) => string.Join(", ", types.Select(x => x.Name));

    /// <summary>
    ///     GH-6019: a specification body as given / when / then lines, in the one-line forms the descriptors
    ///     print themselves, after its status (when not normal) and its rule. Nothing for a missing body, and
    ///     nothing for an empty one with nothing to say about itself.
    /// </summary>
    private static IEnumerable<string> steps(SpecificationBody? body)
    {
        if (body is null) yield break;

        if (body.Status != SpecificationStatus.Normal) yield return $"status: {body.Status.ToString().ToLowerInvariant()}";
        if (body.Rule is { Length: > 0 } rule) yield return $"rule: {rule}";

        foreach (var given in body.GivenEvents) yield return $"given: {given}";
        foreach (var context in body.Context) yield return $"given: {context}";
        if (body.Act is { } act) yield return $"when: {act}";
        foreach (var outcome in body.Outcomes) yield return $"then: {outcome}";
    }

    // "Total: Decimal", then what reflection or a declaration marked it as: identity, tag courseId, generated, pii
    private static string field(FieldDescriptor field)
    {
        var marks = new List<string>();
        if (field.Identity) marks.Add("identity");
        if (field.Tag is { Length: > 0 } tag) marks.Add($"tag {tag}");
        if (field.Generated) marks.Add("generated");
        if (field.Pii) marks.Add("pii");
        return marks.Count == 0 ? field.ToString() : $"{field} ({string.Join(", ", marks)})";
    }
}
