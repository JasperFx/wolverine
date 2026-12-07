using System.Text.Json;
using System.Text.Json.Nodes;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel6007;

// GH-6052: the Mermaid and EM Spec exports carry a slice's Example Mapping rules, its questions and its inferred
// hints. Neither format has a field for them, so they are comments: a %% line under the slice's heading in
// Mermaid, the slice's comments in EM Spec, and a body-less specification's claimed rule on the specification
public class event_model_example_map_exports_6052
{
    private static EventModelDescriptor model()
    {
        var builder = new EventModelBuilder();
        builder.InDomain("Shelter");

        builder.Command("ConfirmAppointment").TriggeredBy(TriggerKind.Http)
            .Against("Appointment").Inferred()
            .Rule("Only a proposed slot can be confirmed")
            .Rule("A confirmed slot is never double booked")
            .Question("Can staff confirm on the client's behalf?")
            .Emits("AppointmentConfirmed")
            .LinksToSpecification("Confirming/confirms a proposed slot", new SpecificationBody
            {
                Rule = "Only a proposed slot can be confirmed",
                GivenEvents = [new GivenEventDescriptor("AppointmentProposed")],
                Act = SpecificationActDescriptor.MessageReceived("ConfirmAppointment"),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted("AppointmentConfirmed")]
            })
            .LinksToSpecification("Confirming/refuses a cancelled slot");

        var built = builder.Build("CritterCrush").WithProvenance(EventModelProvenance.Declared);

        // A body-less specification claiming a rule the slice does not declare, as Bobcat's
        // [BobcatSpec(typeof(X), Rule = "…")] stamps it
        return built with
        {
            Slices = built.Slices.Select(slice => slice with
            {
                Specifications = slice.Specifications.Select(x => x.Identity == "Confirming/refuses a cancelled slot"
                    ? x with { Rule = "A cancelled slot cannot be confirmed" }
                    : x).ToList()
            }).ToList()
        };
    }

    [Fact]
    public void mermaid_writes_rules_questions_and_inferred_hints_under_the_slice_heading()
    {
        var text = EventModelMermaid.Render(model()).ReplaceLineEndings("\n");

        text.ShouldContain("""
                %% ConfirmAppointment (Command) in Shelter
                %% rule: Only a proposed slot can be confirmed
                %% rule: A confirmed slot is never double booked (no example)
                %% rule: A cancelled slot cannot be confirmed (undeclared)
                %% question: Can staff confirm on the client's behalf?
                %% inferred: Against Appointment (a guess, not a decision)

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void mermaid_writes_the_rule_a_specification_with_no_body_claims()
    {
        var text = EventModelMermaid.Render(model()).ReplaceLineEndings("\n");

        text.ShouldContain("    %% spec: Confirming/refuses a cancelled slot\n");
        text.ShouldContain("    %% rule: A cancelled slot cannot be confirmed\n");

        // and a specification with a body still writes its own
        text.ShouldContain("    %% rule: Only a proposed slot can be confirmed\n");
    }

    private static JsonObject confirmSlice()
        => JsonNode.Parse(EventModelEmSpec.Render(model()))!["slices"]!.AsArray()
            .Select(x => x!.AsObject()).Single(x => x["title"]!.GetValue<string>() == "ConfirmAppointment");

    private static string[] comments(JsonObject node)
        => node["comments"]?.AsArray().Select(x => x!["description"]!.GetValue<string>()).ToArray() ?? [];

    [Fact]
    public void emspec_writes_rules_questions_and_inferred_hints_as_the_slice_comments()
    {
        comments(confirmSlice()).ShouldBe([
            "Rule: Only a proposed slot can be confirmed",
            "Rule: A confirmed slot is never double booked (no example)",
            "Rule: A cancelled slot cannot be confirmed (undeclared)",
            "Question: Can staff confirm on the client's behalf?",
            "Inferred: Against Appointment (a guess, not a decision)"
        ]);
    }

    [Fact]
    public void emspec_writes_the_rule_every_specification_claims()
    {
        var specifications = confirmSlice()["specifications"]!.AsArray().Select(x => x!.AsObject()).ToArray();

        comments(specifications.Single(x => x["title"]!.GetValue<string>() == "confirms a proposed slot" ||
                                            x["title"]!.GetValue<string>() == "Confirming/confirms a proposed slot"))
            .ShouldContain("Rule: Only a proposed slot can be confirmed");
        comments(specifications.Single(x => x["title"]!.GetValue<string>() == "refuses a cancelled slot" ||
                                            x["title"]!.GetValue<string>() == "Confirming/refuses a cancelled slot"))
            .ShouldBe(["Rule: A cancelled slot cannot be confirmed"]);
    }

    [Fact]
    public void emspec_with_the_slice_comments_removed_is_still_valid_against_the_published_schema()
    {
        var root = JsonNode.Parse(EventModelEmSpec.Render(model()))!.AsObject();
        foreach (var slice in root["slices"]!.AsArray().Select(x => x!.AsObject()))
        {
            // Every extension this model writes, which is EventModelEmSpec.SchemaExtensions' slice entries
            slice.Remove("comments");
            slice.Remove("chapter");
            slice.Remove("description");
        }

        using var document = JsonDocument.Parse(root.ToJsonString());
        event_model_emspec_6007.Schema.Value.Evaluate(document.RootElement).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void a_slice_with_no_rules_questions_or_guesses_gets_no_comments()
    {
        var builder = new EventModelBuilder();
        builder.Command("Plain").Emits("Happened");
        var json = JsonNode.Parse(EventModelEmSpec.Render(builder.Build("Plain")))!.AsObject();

        json["slices"]![0]!.AsObject().ContainsKey("comments").ShouldBeFalse();
        EventModelMermaid.Render(builder.Build("Plain")).ShouldNotContain("%% rule:");
    }
}
