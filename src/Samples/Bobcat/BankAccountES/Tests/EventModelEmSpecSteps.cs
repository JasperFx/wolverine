using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bobcat.EventModel.Emlang;
using Json.Schema;

namespace BankAccountES.Tests;

/// <summary>
/// wolverine#6007: the assembled model as EM Spec JSON (eventmodelers.ai's <c>config.json</c>), validated against the
/// published schema CoreTests vendors and read back through Bobcat's <see cref="EventModelersJsonReader"/>, which
/// is what <c>bobcat import-event-model</c> reads an EM Spec file with. Every step reports through
/// <see cref="SpecAssert"/>, as <see cref="EventModelSteps"/> does.
/// </summary>
public class EventModelEmSpecSteps(EventModelSteps model)
{
    private static readonly Lazy<JsonSchema> schema = new(() =>
        JsonSchema.FromFile(Path.Combine(AppContext.BaseDirectory, "EmSpec", "eventmodeling.schema.json")));

    private string _json = string.Empty;
    private JsonObject? _export;
    private EmlangBoard? _board;

    [When("the assembled model is written as EM Spec JSON")]
    public void RenderAsEmSpec()
    {
        if (model.AssembledModel is { } m)
        {
            _json = Wolverine.Configuration.EventModeling.EventModelEmSpec.Render(m);
            _export = JsonNode.Parse(_json)!.AsObject();
        }
    }

    private JsonObject? slice(string title)
    {
        var found = _export?["slices"]?.AsArray().Select(x => x!.AsObject()).FirstOrDefault(x => x["title"]!.GetValue<string>() == title);
        SpecAssert.Fact(found is not null, $"No slice '{title}' in the export. Slices: {string.Join(", ", _export?["slices"]?.AsArray().Select(x => x!["title"]) ?? [])}");
        return found;
    }

    private static JsonObject? element(JsonObject? slice, string list, string title)
    {
        var found = slice?[list]?.AsArray().Select(x => x!.AsObject()).FirstOrDefault(x => x["title"]!.GetValue<string>() == title);
        SpecAssert.Fact(found is not null, $"No {list} element '{title}' on the slice '{slice?["title"]}'.");
        return found;
    }

    private static string fieldsOf(JsonObject? element)
        => string.Join(", ", element?["fields"]?.AsArray().Select(x => $"{x!["name"]}:{x["type"]}") ?? []);

    /// <summary>
    /// The published schema allows no property it does not list, and lags the platform's own exports: the export
    /// writes <c>chapter</c> and <c>description</c> on a slice and <c>tag</c> on a field past it
    /// (<c>EventModelEmSpec.SchemaExtensions</c>), and nothing else may fail.
    /// </summary>
    [Then("the file is valid against the EM Spec schema, but for the properties the schema lacks")]
    public void TheFileIsValidAgainstTheSchema()
    {
        using var document = JsonDocument.Parse(_json);
        var results = schema.Value.Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });

        // The failing nodes only (a branch of a passing oneOf is recorded as failed too), without the properties / items
        // roll-ups that repeat a child's failure: what is left is an additionalProperties error on a slice or a field
        // naming the extensions, and the false schema at each such property
        var offending = new List<string>();
        collect(results);
        SpecAssert.Fact(offending.Count == 0, $"The export fails the EM Spec schema at: {string.Join("; ", offending)}");

        void collect(EvaluationResults node)
        {
            if (node.IsValid) return;
            var location = node.InstanceLocation.ToString();
            foreach (var (keyword, message) in node.Errors ?? new Dictionary<string, string>())
            {
                var allowed = keyword switch
                {
                    "properties" or "items" => true,
                    "additionalProperties" => (Regex.IsMatch(location, @"^/slices/\d+$") && Regex.IsMatch(message, @"\[(""(chapter|description)"",?)+\]$"))
                                              || (Regex.IsMatch(location, @"/fields/\d+(/subfields/\d+)*$") && Regex.IsMatch(message, @"\[""tag""\]$"))
                                              || (Regex.IsMatch(location, @"^/slices/\d+/specifications/\d+$") && Regex.IsMatch(message, @"\[(""(context|contextNote|expectError|errorDescription)"",?)+\]$")),
                    "" => Regex.IsMatch(location, @"^/slices/\d+/(chapter|description)$") || Regex.IsMatch(location, @"/fields/\d+(/subfields/\d+)*/tag$")
                          || Regex.IsMatch(location, @"^/slices/\d+/specifications/\d+/(context|contextNote|expectError|errorDescription)$"),
                    "enum" => Regex.IsMatch(location, @"^/slices/\d+/specifications/\d+/when/\d+/type$"),
                    _ => false
                };
                if (!allowed) offending.Add($"{location} {keyword}: {message}");
            }

            foreach (var child in node.Details ?? []) collect(child);
        }
    }

    [Then("the slice {slice} is a {sliceType} slice")]
    public void TheSliceIsOfType(string slice, string sliceType)
    {
        var found = this.slice(slice);
        SpecAssert.Fact(found?["sliceType"]?.GetValue<string>() == sliceType,
            $"The slice '{slice}' is a {found?["sliceType"]} slice, not {sliceType}.");
    }

    [Then("the slice {slice} is in the {context} context with status {status}")]
    public void TheSliceIsInTheContext(string slice, string context, string status)
    {
        var found = this.slice(slice);
        SpecAssert.Fact(found?["context"]?.GetValue<string>() == context, $"The slice '{slice}' is in the context '{found?["context"]}', not '{context}'.");
        SpecAssert.Fact(found?["status"]?.GetValue<string>() == status, $"The slice '{slice}' has the status '{found?["status"]}', not '{status}'.");
    }

    [Then("the screen {screen} of {slice} leads to its command {command}")]
    public void TheScreenLeadsToTheCommand(string slice, string screen, string command)
    {
        var found = element(this.slice(slice), "screens", screen);
        var leadsTo = found?["dependencies"]?.AsArray().Select(x => x!.AsObject())
            .Where(x => x["type"]!.GetValue<string>() == "OUTBOUND")
            .Select(x => $"{x["elementType"]} {x["title"]}")
            .ToList() ?? [];
        SpecAssert.Fact(leadsTo.Contains($"COMMAND {command}"),
            $"The screen '{screen}' leads to [{string.Join(", ", leadsTo)}], not to the command '{command}'.");
    }

    [Then("the command {command} of {slice} is reached at {endpoint}")]
    public void TheCommandIsReachedAt(string slice, string command, string endpoint)
    {
        var found = element(this.slice(slice), "commands", command);
        SpecAssert.Fact(found?["apiEndpoint"]?.GetValue<string>() == endpoint,
            $"The command '{command}' is reached at '{found?["apiEndpoint"]}', not '{endpoint}'.");
    }

    [Then("the {list} element {title} of {slice} has the fields {fields}")]
    public void TheElementHasTheFields(string slice, string list, string title, string fields)
    {
        var found = element(this.slice(slice), list, title);
        var actual = fieldsOf(found);
        SpecAssert.Fact(actual == fields, $"The {list} element '{title}' has the fields [{actual}], expected [{fields}].");
    }

    [Then("the field {field} of the {list} element {title} of {slice} is its identity")]
    public void TheFieldIsTheIdentity(string slice, string list, string title, string field)
    {
        var found = element(this.slice(slice), list, title)?["fields"]?.AsArray().Select(x => x!.AsObject())
            .FirstOrDefault(x => x["name"]!.GetValue<string>() == field);
        SpecAssert.Fact(found?["idAttribute"]?.GetValue<bool>() == true, $"The field '{field}' of '{title}' is not marked idAttribute.");
    }

    /// <summary>A shared event is one element where it is emitted and a linked copy where it is folded.</summary>
    [Then("the event {event} of {slice} is a copy of the one {origin} emits")]
    public void TheEventIsACopyOfTheOneEmittedBy(string slice, string @event, string origin)
    {
        var copy = element(this.slice(slice), "events", @event);
        var original = element(this.slice(origin), "events", @event);
        SpecAssert.Fact(copy?["elementCopy"]?.GetValue<bool>() == true, $"The event '{@event}' of '{slice}' is not marked as a copy.");
        SpecAssert.Fact(original?["elementCopy"]?.GetValue<bool>() == false, $"The event '{@event}' of '{origin}' is a copy itself.");
        SpecAssert.Fact(copy?["linkedId"]?.GetValue<string>() == original?["id"]?.GetValue<string>(),
            $"The event '{@event}' of '{slice}' is linked to '{copy?["linkedId"]}', not to '{original?["id"]}'.");
    }

    [Then("the slice {slice} carries the specification {identity}")]
    public void TheSliceCarriesTheSpecification(string slice, string identity)
    {
        var titles = this.slice(slice)?["specifications"]?.AsArray().Select(x => x!["title"]!.GetValue<string>()).ToList() ?? [];
        SpecAssert.Fact(titles.Contains(identity), $"The slice '{slice}' carries the specifications [{string.Join(", ", titles)}], not '{identity}'.");
    }

    private EmlangBoard board() => _board ??= EventModelersJsonReader.Read(_json);

    [Then("Bobcat reads the file back with the {sliceType} slice {slice}")]
    public void BobcatReadsBackTheSlice(string slice, string sliceType)
    {
        var chapter = board().Chapters.FirstOrDefault(x => x.Name == slice);
        SpecAssert.Fact(chapter is not null, $"Bobcat read no slice '{slice}' back. Slices: {string.Join(", ", board().Chapters.Select(x => x.Name))}");
        SpecAssert.Fact(chapter?.SliceType == sliceType, $"Bobcat read '{slice}' back as a {chapter?.SliceType} slice, not {sliceType}.");
    }

    [Then("Bobcat reads the command {command} of {slice} back with the fields {fields}")]
    public void BobcatReadsTheCommandBackWithTheFields(string slice, string command, string fields)
    {
        var step = board().Chapters.FirstOrDefault(x => x.Name == slice)?.Steps
            .FirstOrDefault(x => x.Kind == EmlangElementKind.Command && x.Label == command);
        var actual = string.Join(", ", step?.Fields.Select(x => $"{x.Name}:{x.Type}") ?? []);
        SpecAssert.Fact(actual == fields, $"Bobcat read the command '{command}' back with the fields [{actual}], expected [{fields}].");
    }

    [Then("Bobcat reads the specification {identity} back on the slice {slice}")]
    public void BobcatReadsTheSpecificationBack(string slice, string identity)
    {
        var names = board().Chapters.FirstOrDefault(x => x.Name == slice)?.Tests.Select(x => x.Name).ToList() ?? [];
        SpecAssert.Fact(names.Contains(identity), $"Bobcat read the specifications [{string.Join(", ", names)}] back on '{slice}', not '{identity}'.");
    }
}
