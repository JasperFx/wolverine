using System.Text.Json;
using CoreTests.Acceptance.EventModel5004;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel6019;

// GH-6019 (jasperfx#1300): a specification's body -- the example it states, as givens, one act and outcomes --
// rides from the manifest or the declaration onto the linked slice, into the JSON event-model writes and into
// the steps describe-event-model lists. Nothing here reads a handler's code to invent one.
public class event_model_spec_bodies_6019
{
    private const string Identity = "Scheduling a visit/books the slot";

    private static readonly Dictionary<string, string> PetOne = new() { ["PetId"] = "pet-1" };

    private static SpecificationBody manifestBody() => new()
    {
        GivenEvents = [new GivenEventDescriptor(nameof(VisitScheduled)) { Values = PetOne, Stream = "pets/pet-1" }],
        Act = SpecificationActDescriptor.MessageReceived(nameof(ScheduleVisit), PetOne),
        Outcomes =
        [
            SpecificationOutcomeDescriptor.EventEmitted(nameof(VisitScheduled), PetOne),
            SpecificationOutcomeDescriptor.Refusal("the slot is already booked", SpecificationRefusalKind.Refused, ["PetId"])
        ]
    };

    private static SpecificationBody declaredBody() => new()
    {
        Rule = "one visit per slot",
        Act = SpecificationActDescriptor.MessageReceived(nameof(ScheduleVisit)),
        Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(VisitScheduled))]
    };

    // The assembled model a manifest is linked onto: one slice handling ScheduleVisit, as Wolverine derives it
    private static EventModelDescriptor derivedModel() => new("Clinic", [
        EventModelSliceDescriptor.Named(nameof(ScheduleVisit)) with
        {
            CommandType = TypeDescriptor.For(typeof(ScheduleVisit)),
            Provenance = EventModelProvenance.Derived
        }
    ]);

    private static SpecificationBindingDescriptor binding(SpecificationBody? body = null)
        => new(Identity) { CommandType = TypeDescriptor.For(typeof(ScheduleVisit)), Body = body };

    // The body records hold lists, so record equality is by reference; compare them as the wire form instead
    private static void shouldBeTheBody(SpecificationBody? actual, SpecificationBody expected)
        => JsonSerializer.Serialize(actual, WolverineEventModelExport.SerializerOptions)
            .ShouldBe(JsonSerializer.Serialize(expected, WolverineEventModelExport.SerializerOptions));

    [Fact]
    public void a_manifest_body_is_written_as_the_specifications_body_on_the_linked_slice()
    {
        var linked = EventModelSpecifications.Link(derivedModel(), [binding(manifestBody())]);

        using var json = JsonDocument.Parse(WolverineEventModelExport.ToJson(linked));
        var specification = json.RootElement.GetProperty("slices")[0].GetProperty("specifications")[0];
        specification.GetProperty("identity").GetString().ShouldBe(Identity);

        var body = specification.GetProperty("body");
        body.GetProperty("givenEvents")[0].GetProperty("event").GetString().ShouldBe(nameof(VisitScheduled));
        body.GetProperty("givenEvents")[0].GetProperty("stream").GetString().ShouldBe("pets/pet-1");

        var act = body.GetProperty("act");
        act.GetProperty("kind").GetString().ShouldBe(nameof(SpecificationActKind.MessageReceived));
        act.GetProperty("subject").GetString().ShouldBe(nameof(ScheduleVisit));
        act.GetProperty("values").GetProperty("PetId").GetString().ShouldBe("pet-1");

        var outcomes = body.GetProperty("outcomes");
        outcomes.GetArrayLength().ShouldBe(2);
        outcomes[0].GetProperty("kind").GetString().ShouldBe(nameof(SpecificationOutcomeKind.EventEmitted));
        outcomes[0].GetProperty("subject").GetString().ShouldBe(nameof(VisitScheduled));
        outcomes[1].GetProperty("kind").GetString().ShouldBe(nameof(SpecificationOutcomeKind.Refusal));
        outcomes[1].GetProperty("reason").GetString().ShouldBe("the slot is already booked");
        outcomes[1].GetProperty("refusalKind").GetString().ShouldBe(nameof(SpecificationRefusalKind.Refused));

        // ...and the file round-trips through the same serializer settings
        var read = WolverineEventModelExport.FromJson(WolverineEventModelExport.ToJson(linked))!;
        shouldBeTheBody(read.Slices.Single().Specifications.Single().Body, manifestBody());
    }

    [Fact]
    public void a_body_declared_on_the_definition_survives_a_manifest_entry_with_none()
    {
        var builder = new EventModelBuilder();
        builder.InChapter("Scheduling");
        builder.Command<ScheduleVisit>().Emits<VisitScheduled>().LinksToSpecification(Identity, declaredBody());
        var declared = builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);

        var linked = EventModelSpecifications.Link(declared, [binding()]);

        var specification = linked.Slices.Single().Specifications.Single();
        specification.Identity.ShouldBe(Identity);
        shouldBeTheBody(specification.Body, declaredBody());
        linked.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_manifest_body_replaces_a_declared_one_for_the_same_identity_without_a_disagreement()
    {
        var builder = new EventModelBuilder();
        builder.InChapter("Scheduling");
        builder.Command<ScheduleVisit>().Emits<VisitScheduled>().LinksToSpecification(Identity, declaredBody());
        var declared = builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);

        var linked = EventModelSpecifications.Link(declared, [binding(manifestBody())]);

        shouldBeTheBody(linked.Slices.Single().Specifications.Single().Body, manifestBody());
        linked.Hotspots.ShouldBeEmpty();
        linked.Slices.Single().Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void the_report_lists_a_bodys_steps_under_the_slice_and_leaves_a_bodiless_spec_as_it_was()
    {
        var builder = new EventModelBuilder();
        builder.InChapter("Scheduling");
        builder.Command<ScheduleVisit>().Emits<VisitScheduled>()
            .LinksToSpecification(Identity, manifestBody() with { Rule = "one visit per slot" })
            .LinksToSpecification("Scheduling a visit/pending", new SpecificationBody { Status = SpecificationStatus.Pending })
            .LinksToSpecification("Scheduling a visit/no body yet");
        var model = builder.Build("Clinic").WithProvenance(EventModelProvenance.Declared);

        var text = EventModelReport.Plain(model).ReplaceLineEndings("\n");

        text.ShouldContain("""
                  spec: Scheduling a visit/books the slot
                    rule: one visit per slot
                    given: VisitScheduled { PetId: pet-1 } on pets/pet-1
                    when: ScheduleVisit { PetId: pet-1 } received
                    then: VisitScheduled { PetId: pet-1 }
                    then: refused: the slot is already booked
                  spec: Scheduling a visit/pending
                    status: pending
                  spec: Scheduling a visit/no body yet

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task the_command_carries_the_manifests_body_into_the_json_it_writes()
    {
        // The 5004 manifest's ScheduleVisit binding carries a body, so the whole --specs path is exercised:
        // load the manifest off the assembly, link, write, read back
        var json = Path.Combine(Path.GetTempPath(), $"event-model-6019-{Guid.NewGuid():N}.json");
        var input = new EventModelInput
        {
            HostBuilder = Host.CreateDefaultBuilder().UseWolverine(opts =>
            {
                opts.ServiceName = "specs-6019";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ScheduleVisitHandler));
            }),
            JsonFlag = json,
            SpecsFlag = [typeof(SpecManifest5004).Assembly.Location]
        };

        var original = Console.Out;
        Console.SetOut(new StringWriter());
        try
        {
            (await new EventModelCommand().Execute(input)).ShouldBeTrue();
            var model = WolverineEventModelExport.FromJson(await File.ReadAllTextAsync(json, TestContext.Current.CancellationToken))!;

            var specification = model.Slices.Single(x => x.CommandType?.Name == nameof(ScheduleVisit)).Specifications.Single();
            specification.Identity.ShouldBe(Identity);
            specification.Body.ShouldNotBeNull();
            specification.Body!.Act!.Kind.ShouldBe(SpecificationActKind.MessageReceived);
            specification.Body.Act.Subject.ShouldBe(nameof(ScheduleVisit));
            specification.Body.Outcomes.Single().Kind.ShouldBe(SpecificationOutcomeKind.EventEmitted);
            specification.Body.Outcomes.Single().Subject.ShouldBe(nameof(VisitScheduled));
        }
        finally
        {
            Console.SetOut(original);
            File.Delete(json);
        }
    }
}
