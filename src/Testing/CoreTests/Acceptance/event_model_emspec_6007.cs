using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bobcat.EventModel.Emlang;
using Bobcat.EventModel.Scenarios;
using JasperFx.CommandLine;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Json.Schema;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel6007;

// GH-6007: the assembled Event Model as EM Spec JSON (eventmodelers.ai's config.json), from
// `event-model --format emspec` and `describe-event-model --emspec`, validated against the published schema
// and read back through Bobcat's reader, which is what `bobcat import-event-model` reads with
public class event_model_emspec_6007
{
    internal static readonly Lazy<JsonSchema> Schema = new(() =>
        JsonSchema.FromFile(Path.Combine(AppContext.BaseDirectory, "Acceptance", "EmSpec", "eventmodeling.schema.json")));

    private static Dictionary<string, string> values(params (string Name, string Value)[] pairs)
        => pairs.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);

    // One slice of every pattern, with everything the format has a place for: shapes with every field flag and a
    // nested record, a tagged field, an actor, an HTTP origin, a shared event emitted in two slices and folded by a
    // view, specifications with bodies of every step kind and one of the identity alone
    private static EventModelDescriptor model()
    {
        var builder = new EventModelBuilder();
        builder.InDomain("Shelter");
        builder.InChapter("BookingAppointments");
        builder.ForAggregate("Appointment");

        builder.Command("ProposeAppointment").TriggeredBy("Staff proposes a slot", TriggerKind.Human)
            .StartsStream("Appointment")
            .Actor("Staff", "staff")
            .Describe("Proposes a slot for an appointment")
            .Describe("AppointmentProposed", "A slot was proposed to the client")
            .Emits("AppointmentProposed").Emits("SlotHeld")
            .LinksToSpecification("Proposing an appointment/holds the slot");

        builder.Command("ConfirmAppointment").TriggeredBy(TriggerKind.Http)
            .Emits("AppointmentConfirmed")
            .LinksToSpecification("Confirming an appointment/confirms a proposed slot", new SpecificationBody
            {
                Rule = "Only a proposed slot can be confirmed",
                Note = "The calendar already shows the slot",
                GivenEvents = [new GivenEventDescriptor("AppointmentProposed") { Values = values(("AppointmentId", "a-1"), ("SlotId", "s-1")) }],
                Context = [new ContextReadModelDescriptor("AppointmentsCalendar") { Values = values(("Date", "2026-12-01")) }],
                Act = SpecificationActDescriptor.HttpRequest("POST", "/appointments/{id}/confirm", "ConfirmAppointment",
                    values(("Reason", "client called")), values(("id", "a-1"))),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted("AppointmentConfirmed", values(("AppointmentId", "a-1")))]
            })
            .LinksToSpecification("Confirming an appointment/refuses a slot nobody proposed", new SpecificationBody
            {
                Act = SpecificationActDescriptor.MessageReceived("ConfirmAppointment", values(("AppointmentId", "a-9"))),
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("No such appointment", SpecificationRefusalKind.NotFound, ["a-9"])]
            });

        builder.View("AppointmentsCalendar").From("AppointmentProposed").From("AppointmentConfirmed")
            .Produces("AppointmentsCalendar")
            .LinksToSpecification("The calendar/lists proposed appointments", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor("AppointmentProposed") { Values = values(("AppointmentId", "a-1")) }],
                Outcomes =
                [
                    SpecificationOutcomeDescriptor.ReadModel("AppointmentsCalendar", SpecificationReadModelShape.Rows, SpecificationMatchMode.Exact) with
                    {
                        Rows = [values(("AppointmentId", "a-1"), ("Status", "Proposed"))]
                    }
                ]
            })
            .LinksToSpecification("The calendar/is empty before anything is proposed", new SpecificationBody
            {
                Outcomes = [SpecificationOutcomeDescriptor.ReadModel("AppointmentsCalendar", SpecificationReadModelShape.None, SpecificationMatchMode.Exact)]
            });

        builder.Automation("RemindOfAppointment").On("AppointmentConfirmed").Reads("AppointmentsCalendar")
            .HandledBy("AppointmentReminder").Command("SendReminder").Emits("ReminderSent")
            .LinksToSpecification("Reminders/nothing is due yet", new SpecificationBody
            {
                Status = SpecificationStatus.Pending,
                Act = SpecificationActDescriptor.TimeAdvances("1 day"),
                Outcomes = [SpecificationOutcomeDescriptor.NothingEmitted()]
            });

        builder.InChapter("Partners");
        builder.Translation("ImportPartnerBookings").NoAggregate().On("PartnerBookingReceived")
            .ExternalSystem("PartnerPortal", ExternalSystemDirection.Inbound)
            .HandledBy("PartnerBookingImporter").Emits("AppointmentProposed");

        builder.Query("GET /appointments/{id}").NoAggregate().TriggeredBy("Staff opens an appointment", TriggerKind.Human)
            .Reads("AppointmentsCalendar")
            .LinksToSpecification("Opening an appointment/shows its slot", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor("AppointmentProposed") { Values = values(("AppointmentId", "a-1")) }],
                Act = SpecificationActDescriptor.ReadModelQueried("AppointmentsCalendar", values(("AppointmentId", "a-1"))),
                Outcomes = [SpecificationOutcomeDescriptor.ReadModel("AppointmentsCalendar", SpecificationReadModelShape.Partial, SpecificationMatchMode.Subset, values(("SlotId", "s-1")))]
            });

        builder.Shape("ProposeAppointment")
            .Field("AppointmentId").OfType<Guid>().Identity().Tagged("appointmentId")
            .Field("SlotId")
            .Field("Notes").Optional()
            .Field("Attendees").Many()
            .Field("RequestedAt").OfType<DateTimeOffset>().Generated()
            .Field("ContactEmail").Pii()
            .Field("Address").OfType("PostalAddress");
        builder.Shape("PostalAddress").Field("Street").Field("Postcode").OfType<int>();
        builder.Shape("AppointmentProposed")
            .Field("AppointmentId").OfType<Guid>().Tagged("appointmentId")
            .Field("SlotId").From("ProposeAppointment", "SlotId");
        builder.Shape("AppointmentConfirmed")
            .Field("AppointmentId").OfType<Guid>().Tagged("appointmentId")
            .Field("ConfirmedAt").OfType<DateTimeOffset>().Generated();

        var model = builder.Build("CritterCrush").WithProvenance(EventModelProvenance.Declared);

        // The HTTP origin Wolverine.HTTP stamps on a chain; the fluent API has no word for it
        return model with
        {
            Slices = model.Slices.Select(x => x.Name switch
            {
                "ProposeAppointment" => x with { TriggerOrigin = new PublisherOrigin { HttpMethod = "POST", HttpRoute = "/appointments" } },
                "ConfirmAppointment" => x with { TriggerOrigin = new PublisherOrigin { HttpMethod = "POST", HttpRoute = "/appointments/{id}/confirm" } },
                _ => x
            }).ToList()
        };
    }

    private static JsonObject exported() => JsonNode.Parse(EventModelEmSpec.Render(model()))!.AsObject();

    private static JsonObject slice(JsonObject export, string title)
        => export["slices"]!.AsArray().Select(x => x!.AsObject()).Single(x => x["title"]!.GetValue<string>() == title);

    private static JsonObject element(JsonObject slice, string list, string title)
        => slice[list]!.AsArray().Select(x => x!.AsObject()).Single(x => x["title"]!.GetValue<string>() == title);

    private static string[] titles(JsonObject slice, string list)
        => slice[list]!.AsArray().Select(x => x!["title"]!.GetValue<string>()).ToArray();

    private static string[] dependencies(JsonObject element, string direction)
        => element["dependencies"]!.AsArray().Select(x => x!.AsObject())
            .Where(x => x["type"]!.GetValue<string>() == direction)
            .Select(x => $"{x["elementType"]} {x["title"]}")
            .ToArray();

    [Fact]
    public void every_pattern_is_a_slice_of_its_type_with_its_context_chapter_and_status()
    {
        var export = exported();
        var slices = export["slices"]!.AsArray().Select(x => x!.AsObject()).ToList();

        slices.Select(x => x["title"]!.GetValue<string>()).ShouldBe([
            "ProposeAppointment", "ConfirmAppointment", "AppointmentsCalendar", "RemindOfAppointment",
            "ImportPartnerBookings", "GET /appointments/{id}"
        ]);
        slices.Select(x => x["sliceType"]!.GetValue<string>()).ShouldBe([
            "STATE_CHANGE", "STATE_CHANGE", "STATE_VIEW", "AUTOMATION", "TRANSLATION", "STATE_VIEW"
        ]);
        slices.Select(x => x["index"]!.GetValue<int>()).ShouldBe([0, 1, 2, 3, 4, 5]);

        var propose = slice(export, "ProposeAppointment");
        propose["id"]!.GetValue<string>().ShouldBe("ProposeAppointment");
        propose["context"]!.GetValue<string>().ShouldBe("Shelter");
        propose["chapter"]!.GetValue<string>().ShouldBe("BookingAppointments");
        propose["description"]!.GetValue<string>().ShouldBe("Proposes a slot for an appointment");
        propose["aggregates"]!.AsArray().Select(x => x!.GetValue<string>()).ShouldBe(["Appointment"]);
        propose["tables"]!.AsArray().ShouldBeEmpty();

        // Declared only, so planned; a pending example blocks its slice
        propose["status"]!.GetValue<string>().ShouldBe("Planned");
        slice(export, "RemindOfAppointment")["status"]!.GetValue<string>().ShouldBe("Blocked");

        slice(export, "ImportPartnerBookings")["chapter"]!.GetValue<string>().ShouldBe("Partners");
        slice(export, "ImportPartnerBookings")["aggregates"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public void the_elements_of_a_slice_are_the_ones_the_format_has_a_kind_for()
    {
        var export = exported();

        var propose = slice(export, "ProposeAppointment");
        titles(propose, "screens").ShouldBe(["Staff proposes a slot"]);
        titles(propose, "commands").ShouldBe(["ProposeAppointment"]);
        titles(propose, "events").ShouldBe(["AppointmentProposed", "SlotHeld"]);
        titles(propose, "readmodels").ShouldBeEmpty();
        titles(propose, "processors").ShouldBeEmpty();

        var command = element(propose, "commands", "ProposeAppointment");
        command["type"]!.GetValue<string>().ShouldBe("COMMAND");
        command["aggregate"]!.GetValue<string>().ShouldBe("Appointment");
        command["createsAggregate"]!.GetValue<bool>().ShouldBeTrue();
        command["apiEndpoint"]!.GetValue<string>().ShouldBe("POST /appointments");
        command["slice"]!.GetValue<string>().ShouldBe("ProposeAppointment");
        command["domain"]!.GetValue<string>().ShouldBe("Shelter");

        var proposed = element(propose, "events", "AppointmentProposed");
        proposed["type"]!.GetValue<string>().ShouldBe("EVENT");
        proposed["aggregate"]!.GetValue<string>().ShouldBe("Appointment");
        proposed["context"]!.GetValue<string>().ShouldBe("INTERNAL");
        proposed["description"]!.GetValue<string>().ShouldBe("A slot was proposed to the client");

        // A view: the events it folds and the read model it builds
        var calendar = slice(export, "AppointmentsCalendar");
        titles(calendar, "events").ShouldBe(["AppointmentProposed", "AppointmentConfirmed"]);
        titles(calendar, "readmodels").ShouldBe(["AppointmentsCalendar"]);
        titles(calendar, "commands").ShouldBeEmpty();

        // An automation: its handler is the processor
        var remind = slice(export, "RemindOfAppointment");
        titles(remind, "processors").ShouldBe(["AppointmentReminder"]);
        element(remind, "processors", "AppointmentReminder")["type"]!.GetValue<string>().ShouldBe("AUTOMATION");
        titles(remind, "readmodels").ShouldBe(["AppointmentsCalendar"]);
        titles(remind, "commands").ShouldBe(["SendReminder"]);
        titles(remind, "events").ShouldBe(["AppointmentConfirmed", "ReminderSent"]);

        // A translation's inbound event is the other system's
        var import = slice(export, "ImportPartnerBookings");
        element(import, "events", "PartnerBookingReceived")["context"]!.GetValue<string>().ShouldBe("EXTERNAL");
        element(import, "events", "AppointmentProposed")["context"]!.GetValue<string>().ShouldBe("INTERNAL");
        titles(import, "processors").ShouldBe(["PartnerBookingImporter"]);

        // A query: its screen and what it reads; a command slice's handler is not a processor
        var query = slice(export, "GET /appointments/{id}");
        titles(query, "screens").ShouldBe(["Staff opens an appointment"]);
        titles(query, "readmodels").ShouldBe(["AppointmentsCalendar"]);
        slice(export, "ConfirmAppointment")["processors"]!.AsArray().ShouldBeEmpty();
        // No label a person could reach, so no screen
        slice(export, "ConfirmAppointment")["screens"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public void fields_come_from_the_shapes_with_the_formats_types_and_flags()
    {
        var export = exported();
        var command = element(slice(export, "ProposeAppointment"), "commands", "ProposeAppointment");
        var fields = command["fields"]!.AsArray().Select(x => x!.AsObject()).ToDictionary(x => x["name"]!.GetValue<string>());

        fields.Keys.ShouldBe(["AppointmentId", "SlotId", "Notes", "Attendees", "RequestedAt", "ContactEmail", "Address"]);

        var id = fields["AppointmentId"];
        id["type"]!.GetValue<string>().ShouldBe("UUID");
        id["cardinality"]!.GetValue<string>().ShouldBe("Single");
        id["idAttribute"]!.GetValue<bool>().ShouldBeTrue();
        id["optional"]!.GetValue<bool>().ShouldBeFalse();
        id["tag"]!.GetValue<bool>().ShouldBeTrue();

        fields["SlotId"]["type"]!.GetValue<string>().ShouldBe("String");
        fields["SlotId"]["idAttribute"]!.GetValue<bool>().ShouldBeFalse();
        fields["SlotId"].ContainsKey("tag").ShouldBeFalse();
        fields["Notes"]["optional"]!.GetValue<bool>().ShouldBeTrue();
        fields["Attendees"]["cardinality"]!.GetValue<string>().ShouldBe("List");
        fields["RequestedAt"]["type"]!.GetValue<string>().ShouldBe("DateTime");
        fields["RequestedAt"]["generated"]!.GetValue<bool>().ShouldBeTrue();
        fields["ContactEmail"]["pii"]!.GetValue<bool>().ShouldBeTrue();

        // A nested record is Custom with its name as the schema and its own fields as subfields
        var address = fields["Address"];
        address["type"]!.GetValue<string>().ShouldBe("Custom");
        address["schema"]!.GetValue<string>().ShouldBe("PostalAddress");
        address["subfields"]!.AsArray().Select(x => $"{x!["name"]}:{x["type"]}").ShouldBe(["Street:String", "Postcode:Int"]);

        // A mapping names the source field; the source type has no place
        var proposed = element(slice(export, "ProposeAppointment"), "events", "AppointmentProposed");
        proposed["fields"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "SlotId")!["mapping"]!.GetValue<string>().ShouldBe("SlotId");

        // A type the model has no shape for has no fields
        element(slice(export, "ProposeAppointment"), "events", "SlotHeld")["fields"]!.AsArray().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(string), "String")]
    [InlineData(typeof(bool), "Boolean")]
    [InlineData(typeof(int), "Int")]
    [InlineData(typeof(short), "Int")]
    [InlineData(typeof(long), "Long")]
    [InlineData(typeof(double), "Double")]
    [InlineData(typeof(float), "Double")]
    [InlineData(typeof(decimal), "Decimal")]
    [InlineData(typeof(DateOnly), "Date")]
    [InlineData(typeof(DateTime), "DateTime")]
    [InlineData(typeof(DateTimeOffset), "DateTime")]
    [InlineData(typeof(Guid), "UUID")]
    [InlineData(typeof(RenameThing), "Custom")]
    public void clr_types_reduce_to_the_formats_field_types(Type type, string expected)
    {
        EventModelEmSpec.FieldType(TypeDescriptor.For(type)).ShouldBe(expected);
    }

    [Fact]
    public void a_shared_element_is_one_element_where_it_originates_and_a_linked_copy_everywhere_else()
    {
        var export = exported();

        var origin = element(slice(export, "ProposeAppointment"), "events", "AppointmentProposed");
        origin["elementCopy"]!.GetValue<bool>().ShouldBeFalse();
        origin["linkedId"]!.GetValue<string>().ShouldBe(origin["id"]!.GetValue<string>());

        // The view folds it and the translation emits it too: both are copies of the first emitter's
        foreach (var copy in new[]
                 {
                     element(slice(export, "AppointmentsCalendar"), "events", "AppointmentProposed"),
                     element(slice(export, "ImportPartnerBookings"), "events", "AppointmentProposed")
                 })
        {
            copy["elementCopy"]!.GetValue<bool>().ShouldBeTrue();
            copy["linkedId"]!.GetValue<string>().ShouldBe(origin["id"]!.GetValue<string>());
            copy["id"]!.GetValue<string>().ShouldNotBe(origin["id"]!.GetValue<string>());
        }

        // The read model originates where it is produced, and is a copy where it is read
        var produced = element(slice(export, "AppointmentsCalendar"), "readmodels", "AppointmentsCalendar");
        produced["elementCopy"]!.GetValue<bool>().ShouldBeFalse();
        element(slice(export, "RemindOfAppointment"), "readmodels", "AppointmentsCalendar")["linkedId"]!.GetValue<string>()
            .ShouldBe(produced["id"]!.GetValue<string>());
        element(slice(export, "GET /appointments/{id}"), "readmodels", "AppointmentsCalendar")["elementCopy"]!.GetValue<bool>().ShouldBeTrue();

        // Every id is unique across the file
        var ids = export["slices"]!.AsArray()
            .SelectMany(x => new[] { "screens", "commands", "events", "readmodels", "processors" }.SelectMany(list => (IEnumerable<JsonNode?>)x![list]!.AsArray()))
            .Select(x => x!["id"]!.GetValue<string>())
            .ToList();
        ids.Distinct().Count().ShouldBe(ids.Count);
    }

    [Fact]
    public void dependencies_follow_the_computed_edges_and_the_cross_slice_links()
    {
        var export = exported();
        var propose = slice(export, "ProposeAppointment");

        // Within the slice: screen -> command -> events, the aggregate between them folded away
        dependencies(element(propose, "screens", "Staff proposes a slot"), "OUTBOUND").ShouldBe(["COMMAND ProposeAppointment"]);
        dependencies(element(propose, "commands", "ProposeAppointment"), "INBOUND").ShouldBe(["SCREEN Staff proposes a slot"]);
        dependencies(element(propose, "commands", "ProposeAppointment"), "OUTBOUND").ShouldBe(["EVENT AppointmentProposed", "EVENT SlotHeld"]);
        dependencies(element(propose, "events", "SlotHeld"), "INBOUND").ShouldBe(["COMMAND ProposeAppointment"]);

        // Across slices: the emitted event feeds the read model the view builds from its copy
        dependencies(element(propose, "events", "AppointmentProposed"), "OUTBOUND").ShouldBe(["READMODEL AppointmentsCalendar"]);
        var calendar = slice(export, "AppointmentsCalendar");
        dependencies(element(calendar, "readmodels", "AppointmentsCalendar"), "INBOUND")
            .ShouldBe(["EVENT AppointmentProposed", "EVENT AppointmentConfirmed"]);
        dependencies(element(calendar, "events", "AppointmentProposed"), "OUTBOUND").ShouldBe(["READMODEL AppointmentsCalendar"]);

        // An automation: event and read model -> processor -> command -> event, and the read model it reads is fed
        // by the view that produces it
        var remind = slice(export, "RemindOfAppointment");
        dependencies(element(remind, "processors", "AppointmentReminder"), "INBOUND")
            .ShouldBe(["EVENT AppointmentConfirmed", "READMODEL AppointmentsCalendar"]);
        dependencies(element(remind, "processors", "AppointmentReminder"), "OUTBOUND").ShouldBe(["COMMAND SendReminder"]);
        dependencies(element(remind, "commands", "SendReminder"), "OUTBOUND").ShouldBe(["EVENT ReminderSent"]);
        // ...and by the query's screen that shows it
        dependencies(element(calendar, "readmodels", "AppointmentsCalendar"), "OUTBOUND")
            .ShouldBe(["AUTOMATION AppointmentReminder", "SCREEN Staff opens an appointment"]);
    }

    [Fact]
    public void the_actor_rides_the_slice()
    {
        var export = exported();
        var actors = slice(export, "ProposeAppointment")["actors"]!.AsArray().Select(x => x!.AsObject()).ToList();

        var staff = actors.ShouldHaveSingleItem();
        staff["name"]!.GetValue<string>().ShouldBe("Staff");
        staff["authRequired"]!.GetValue<bool>().ShouldBeTrue();
        staff["rolesRequired"]!.AsArray().Select(x => x!.GetValue<string>()).ShouldBe(["staff"]);

        slice(export, "ConfirmAppointment").ContainsKey("actors").ShouldBeFalse();
    }

    [Fact]
    public void a_specification_body_becomes_given_when_then_steps_with_examples()
    {
        var export = exported();
        var confirm = slice(export, "ConfirmAppointment");
        var specifications = confirm["specifications"]!.AsArray().Select(x => x!.AsObject()).ToList();
        specifications.Select(x => x["title"]!.GetValue<string>()).ShouldBe([
            "Confirming an appointment/confirms a proposed slot",
            "Confirming an appointment/refuses a slot nobody proposed"
        ]);

        var confirms = specifications[0];
        confirms["sliceName"]!.GetValue<string>().ShouldBe("ConfirmAppointment");
        confirms["linkedId"]!.GetValue<string>().ShouldBe(element(confirm, "commands", "ConfirmAppointment")["id"]!.GetValue<string>());
        // The platform's own fields where it has them, comments for the rest
        confirms["contextNote"]!.GetValue<string>().ShouldBe("The calendar already shows the slot");
        confirms["comments"]!.AsArray().Select(x => x!["description"]!.GetValue<string>())
            .ShouldBe(["Rule: Only a proposed slot can be confirmed"]);

        // Given: the prior event, linked to the element that originates it; the context read model as the context
        var given = confirms["given"]!.AsArray().Select(x => x!.AsObject()).ToList();
        given.Select(x => $"{x["type"]} {x["title"]}").ShouldBe(["SPEC_EVENT AppointmentProposed"]);
        given[0]["linkedId"]!.GetValue<string>()
            .ShouldBe(element(slice(export, "ProposeAppointment"), "events", "AppointmentProposed")["id"]!.GetValue<string>());
        given[0]["fields"]!.AsArray().Select(x => $"{x!["name"]}:{x["type"]}={x["example"]}")
            .ShouldBe(["AppointmentId:UUID=a-1", "SlotId:String=s-1"]);
        var context = confirms["context"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        context["type"]!.GetValue<string>().ShouldBe("SPEC_READMODEL");
        context["title"]!.GetValue<string>().ShouldBe("AppointmentsCalendar");
        context["fields"]!.AsArray().Select(x => $"{x!["name"]}={x["example"]}").ShouldBe(["Date=2026-12-01"]);
        confirms.ContainsKey("expectError").ShouldBeFalse();

        // When: the HTTP request as the command, its body values and route values as fields
        var when = confirms["when"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        when["type"]!.GetValue<string>().ShouldBe("SPEC_COMMAND");
        when["title"]!.GetValue<string>().ShouldBe("ConfirmAppointment");
        when["fields"]!.AsArray().Select(x => $"{x!["name"]}={x["example"]}").ShouldBe(["Reason=client called", "id=a-1"]);

        // Then: the event emitted
        var then = confirms["then"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        then["type"]!.GetValue<string>().ShouldBe("SPEC_EVENT");
        then["title"]!.GetValue<string>().ShouldBe("AppointmentConfirmed");
        then["fields"]!.AsArray().Select(x => $"{x!["name"]}:{x["type"]}={x["example"]}").ShouldBe(["AppointmentId:UUID=a-1"]);

        // A refusal is the platform's expectError with the reason as the errorDescription, and nothing in then
        var refuses = specifications[1];
        refuses["given"]!.AsArray().ShouldBeEmpty();
        refuses.ContainsKey("context").ShouldBeFalse();
        refuses["when"]!.AsArray().Select(x => $"{x!["type"]} {x["title"]}").ShouldBe(["SPEC_COMMAND ConfirmAppointment"]);
        refuses["then"]!.AsArray().ShouldBeEmpty();
        refuses["expectError"]!.GetValue<bool>().ShouldBeTrue();
        refuses["errorDescription"]!.GetValue<string>().ShouldBe("No such appointment");
        refuses.ContainsKey("comments").ShouldBeFalse();
        refuses.ContainsKey("contextNote").ShouldBeFalse();

        // A query of a read model is the platform's QUERY step
        var opens = slice(export, "GET /appointments/{id}")["specifications"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        var query = opens["when"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        query["type"]!.GetValue<string>().ShouldBe("QUERY");
        query["title"]!.GetValue<string>().ShouldBe("AppointmentsCalendar");
        query["fields"]!.AsArray().Select(x => $"{x!["name"]}={x["example"]}").ShouldBe(["AppointmentId=a-1"]);
        opens["then"]!.AsArray().Select(x => $"{x!["type"]} {x["title"]}").ShouldBe(["SPEC_READMODEL AppointmentsCalendar"]);

        // A read model's rows are examples; an empty one expects an empty list
        var calendar = slice(export, "AppointmentsCalendar")["specifications"]!.AsArray().Select(x => x!.AsObject()).ToList();
        var lists = calendar[0]["then"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        lists["type"]!.GetValue<string>().ShouldBe("SPEC_READMODEL");
        lists["examples"]!.AsArray().Select(x => x!.ToJsonString()).ShouldBe(["""{"AppointmentId":"a-1","Status":"Proposed"}"""]);
        lists.ContainsKey("expectEmptyList").ShouldBeFalse();
        calendar[0]["when"]!.AsArray().ShouldBeEmpty();
        var empty = calendar[1]["then"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        empty["expectEmptyList"]!.GetValue<bool>().ShouldBeTrue();

        // What no step type says is a comment
        var reminders = slice(export, "RemindOfAppointment")["specifications"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();
        reminders["when"]!.AsArray().ShouldBeEmpty();
        reminders["then"]!.AsArray().ShouldBeEmpty();
        reminders["comments"]!.AsArray().Select(x => x!["description"]!.GetValue<string>()).ShouldBe(["When: time advances by 1 day"]);
    }

    [Fact]
    public void a_specification_without_a_body_is_its_identity_alone()
    {
        var export = exported();
        var specification = slice(export, "ProposeAppointment")["specifications"]!.AsArray().Select(x => x!.AsObject()).ShouldHaveSingleItem();

        specification["title"]!.GetValue<string>().ShouldBe("Proposing an appointment/holds the slot");
        specification["given"]!.AsArray().ShouldBeEmpty();
        specification["when"]!.AsArray().ShouldBeEmpty();
        specification["then"]!.AsArray().ShouldBeEmpty();
        specification.ContainsKey("comments").ShouldBeFalse();
    }

    // The schema

    private sealed record SchemaError(string Location, string Keyword, string Message);

    /// <summary>
    ///     Every error of a strict validation that makes the document invalid: the hierarchical output walked down
    ///     through failing nodes only (a branch of a passing oneOf is recorded as failed too, and is not one), without
    ///     the <c>properties</c> and <c>items</c> roll-ups that only repeat a child's failure.
    /// </summary>
    private static List<SchemaError> errorsAgainstTheSchema(string json)
    {
        using var document = JsonDocument.Parse(json);
        var results = Schema.Value.Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        var errors = new List<SchemaError>();
        collect(results);
        return errors;

        void collect(EvaluationResults node)
        {
            if (node.IsValid) return;
            foreach (var (keyword, message) in node.Errors ?? new Dictionary<string, string>())
            {
                if (keyword is "properties" or "items") continue;
                errors.Add(new SchemaError(node.InstanceLocation.ToString(), keyword, message));
            }

            foreach (var child in node.Details ?? []) collect(child);
        }
    }

    /// <summary>The export without the properties the published schema has no entry for.</summary>
    private static string withoutTheExtensions(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        foreach (var slice in root["slices"]!.AsArray().Select(x => x!.AsObject()))
        {
            slice.Remove("chapter");
            slice.Remove("description");
            slice.Remove("comments");
            foreach (var list in new[] { "screens", "commands", "events", "readmodels", "processors" })
            foreach (var element in slice[list]!.AsArray().Select(x => x!.AsObject()))
            {
                untag(element["fields"]!.AsArray());
            }

            foreach (var specification in slice["specifications"]!.AsArray().Select(x => x!.AsObject()))
            {
                foreach (var property in new[] { "context", "contextNote", "expectError", "errorDescription" }) specification.Remove(property);
                foreach (var step in specification["when"]!.AsArray().Select(x => x!.AsObject()))
                {
                    if (step["type"]!.GetValue<string>() == "QUERY") step["type"] = "SPEC_READMODEL";
                }
            }
        }

        return root.ToJsonString();

        static void untag(JsonArray fields)
        {
            foreach (var field in fields.Select(x => x!.AsObject()))
            {
                field.Remove("tag");
                if (field["subfields"] is JsonArray subfields) untag(subfields);
            }
        }
    }

    [Fact]
    public void the_export_fails_the_published_schema_on_exactly_the_listed_extensions_and_on_nothing_else()
    {
        var json = EventModelEmSpec.Render(model());
        var errors = errorsAgainstTheSchema(json);

        // Every failure is an additional property on a slice, a field or a specification, or the QUERY step type, and
        // only the ones written past the schema: the object's additionalProperties error naming them, the false
        // schema at each property itself, and the enum at the step's type
        errors.ShouldNotBeEmpty();
        errors.Select(x => x.Keyword).Distinct().OrderBy(x => x).ShouldBe(["", "additionalProperties", "enum"]);

        var onASlice = new Regex(@"^/slices/\d+$");
        var onAField = new Regex(@"/fields/\d+(/subfields/\d+)*$");
        var onASpecification = new Regex(@"^/slices/\d+/specifications/\d+$");
        var sliceExtensions = new Regex(@"\[(""(chapter|description|comments)"",?)+\]$");
        var fieldExtensions = new Regex(@"\[""tag""\]$");
        var specificationExtensions = new Regex(@"\[(""(context|contextNote|expectError|errorDescription)"",?)+\]$");
        var sliceProperty = new Regex(@"^/slices/\d+/(chapter|description|comments)$");
        var fieldProperty = new Regex(@"/fields/\d+(/subfields/\d+)*/tag$");
        var specificationProperty = new Regex(@"^/slices/\d+/specifications/\d+/(context|contextNote|expectError|errorDescription)$");
        var queryType = new Regex(@"^/slices/\d+/specifications/\d+/when/\d+/type$");
        errors.Where(x => x.Keyword == "additionalProperties")
            .Where(x => !(onASlice.IsMatch(x.Location) && sliceExtensions.IsMatch(x.Message))
                        && !(onAField.IsMatch(x.Location) && fieldExtensions.IsMatch(x.Message))
                        && !(onASpecification.IsMatch(x.Location) && specificationExtensions.IsMatch(x.Message)))
            .ShouldBeEmpty();
        errors.Where(x => x.Keyword == "")
            .Where(x => !sliceProperty.IsMatch(x.Location) && !fieldProperty.IsMatch(x.Location) && !specificationProperty.IsMatch(x.Location))
            .ShouldBeEmpty();
        errors.Where(x => x.Keyword == "enum").Where(x => !queryType.IsMatch(x.Location)).ShouldBeEmpty();
        errors.Count(x => x.Keyword == "additionalProperties" && onASlice.IsMatch(x.Location)).ShouldBe(6);
        errors.Any(x => fieldProperty.IsMatch(x.Location)).ShouldBeTrue();
        errors.Any(x => specificationProperty.IsMatch(x.Location)).ShouldBeTrue();
        errors.Count(x => queryType.IsMatch(x.Location)).ShouldBe(1);

        EventModelEmSpec.SchemaExtensions.Select(x => $"{x.On}.{x.Property}").ShouldBe([
            "slice.chapter", "slice.description", "slice.comments", "field.tag",
            "specification.context", "specification.contextNote", "specification.expectError", "specification.errorDescription",
            "step.type: QUERY"
        ]);
    }

    [Fact]
    public void without_the_extensions_the_export_is_valid_against_the_published_schema()
    {
        errorsAgainstTheSchema(withoutTheExtensions(EventModelEmSpec.Render(model()))).ShouldBeEmpty();
    }

    // Bobcat's reader, which `bobcat import-event-model` reads an EM Spec file with

    [Fact]
    public void bobcat_reads_the_export_back_with_its_slices_elements_fields_and_scenarios()
    {
        var json = EventModelEmSpec.Render(model());
        EventModelersJsonReader.Sniff(json).ShouldBe(Bobcat.EventModel.EventModelFileKind.EventModelersConfig);

        var board = EventModelersJsonReader.Read(json);
        board.Chapters.Select(x => x.Name).ShouldBe([
            "ProposeAppointment", "ConfirmAppointment", "AppointmentsCalendar", "RemindOfAppointment",
            "ImportPartnerBookings", "GET /appointments/{id}"
        ]);

        var propose = board.Chapters[0];
        propose.BoardChapter.ShouldBe("BookingAppointments");
        propose.SliceType.ShouldBe("Command");
        propose.Status.ShouldBe("Planned");
        propose.Description.ShouldBe("Proposes a slot for an appointment");
        var actor = propose.Actors.ShouldHaveSingleItem();
        actor.Name.ShouldBe("Staff");
        actor.AuthRequired.ShouldBeTrue();
        actor.Roles.ShouldBe(["staff"]);

        // The steps, in the board's order: screen, command, events
        propose.Steps.Select(x => $"{x.Kind} {x.Label}").ShouldBe([
            "Screen Staff proposes a slot", "Command ProposeAppointment", "Event AppointmentProposed", "Event SlotHeld"
        ]);
        var command = propose.Steps[1];
        command.Stream.ShouldBe("Appointment");
        command.ApiEndpoint.ShouldBe("POST /appointments");
        command.Identities.ShouldBe(["AppointmentId"]);
        command.Generated.ShouldBe(["RequestedAt"]);
        command.TagFields.ShouldBe(["AppointmentId"]);
        command.Fields.Select(x => $"{x.Name}:{x.Type}").ShouldBe([
            "AppointmentId:UUID", "SlotId:String", "Notes:String", "Attendees:String", "RequestedAt:DateTime", "ContactEmail:String", "Address:Custom"
        ]);
        command.Fields.Single(x => x.Name == "Notes").Optional.ShouldBeTrue();
        command.Fields.Single(x => x.Name == "Attendees").List.ShouldBeTrue();
        command.Fields.Single(x => x.Name == "ContactEmail").Pii.ShouldBeTrue();
        var address = command.Fields.Single(x => x.Name == "Address");
        address.Schema.ShouldBe("PostalAddress");
        address.Subfields.Select(x => $"{x.Name}:{x.Type}").ShouldBe(["Street:String", "Postcode:Int"]);
        propose.Steps[2].Stream.ShouldBe("Appointment");
        propose.Steps[2].Description.ShouldBe("A slot was proposed to the client");
        propose.Steps[2].Fields.Single(x => x.Name == "SlotId").Mapping.ShouldBe("SlotId");

        var view = board.Chapters[2];
        view.SliceType.ShouldBe("View");
        view.Steps.Select(x => $"{x.Kind} {x.Label}").ShouldBe(["Event AppointmentProposed", "Event AppointmentConfirmed", "View AppointmentsCalendar"]);
        board.Chapters[3].SliceType.ShouldBe("Automation");
        board.Chapters[3].Status.ShouldBe("Blocked");
        board.Chapters[3].Steps.Single(x => x.Kind == EmlangElementKind.Command).Props["triggeredBy"].ShouldBe("AppointmentReminder");
        board.Chapters[4].SliceType.ShouldBe("Translation");
        board.Chapters[4].BoardChapter.ShouldBe("Partners");

        // The scenarios, lowered to Bobcat's typed scenario model
        var confirm = board.Chapters[1];
        confirm.Tests.Select(x => x.Name).ShouldBe([
            "Confirming an appointment/confirms a proposed slot",
            "Confirming an appointment/refuses a slot nobody proposed"
        ]);

        // The note comes back from contextNote; the rule travels as a comment, which the reader does not read
        var confirms = confirm.Tests[0].Model;
        confirms.Note.ShouldBe("The calendar already shows the slot");
        var given = confirms.GivenEvents.ShouldHaveSingleItem();
        given.Event.ShouldBe("AppointmentProposed");
        given.Values.ShouldBe(values(("AppointmentId", "a-1"), ("SlotId", "s-1")));
        // Resolved to the element by its link, so the stream and the tag come back with it
        given.Stream.ShouldBe("Appointment");
        given.Tags.ShouldBe(values(("AppointmentId", "a-1")));
        confirms.Context.ShouldHaveSingleItem().ReadModel.ShouldBe("AppointmentsCalendar");

        // The command's apiEndpoint makes the act an HTTP request, with the route's value where the route has a hole
        var request = confirms.Act.ShouldBeOfType<HttpRequest>();
        request.Method.ShouldBe("POST");
        request.Route.ShouldBe("/appointments/{id}/confirm");
        request.Body.ShouldBe("ConfirmAppointment");
        request.Values.ShouldBe(values(("Reason", "client called"), ("id", "a-1")));
        request.RouteValues.ShouldBe(values(("id", "a-1")));

        var emitted = confirms.Outcomes.ShouldHaveSingleItem().ShouldBeOfType<EventEmitted>();
        emitted.Event.ShouldBe("AppointmentConfirmed");
        emitted.Values.ShouldBe(values(("AppointmentId", "a-1")));
        emitted.Stream.ShouldBe("Appointment");
        emitted.Tags.ShouldBe(values(("AppointmentId", "a-1")));
        // The generated member is left out of the comparison, from the element's fields
        emitted.IgnoredMembers.ShouldBe(["ConfirmedAt"]);

        // The format has one command step, so a message received by a command that also has an HTTP endpoint comes
        // back as a request to that endpoint
        var refuses = confirm.Tests[1].Model;
        refuses.Act.ShouldBeOfType<HttpRequest>().Body.ShouldBe("ConfirmAppointment");
        var refusal = refuses.Outcomes.ShouldHaveSingleItem().ShouldBeOfType<Refusal>();
        refusal.Reason.ShouldBe("No such appointment");

        // The QUERY step is the query act
        var opens = board.Chapters[5].Tests.ShouldHaveSingleItem().Model;
        opens.Act.ShouldBeOfType<ReadModelQueried>().ReadModel.ShouldBe("AppointmentsCalendar");
        opens.Outcomes.ShouldHaveSingleItem().ShouldBeOfType<ReadModelOutcome>().Shape.ShouldBe(ReadModelShape.Partial);

        var lists = board.Chapters[2].Tests[0].Model.Outcomes.ShouldHaveSingleItem().ShouldBeOfType<ReadModelOutcome>();
        lists.Shape.ShouldBe(ReadModelShape.Rows);
        lists.Rows.ShouldHaveSingleItem().ShouldBe(values(("AppointmentId", "a-1"), ("Status", "Proposed")));
        board.Chapters[2].Tests[1].Model.Outcomes.ShouldHaveSingleItem().ShouldBeOfType<ReadModelOutcome>().Shape.ShouldBe(ReadModelShape.None);

        // An identity-only specification is a scenario with nothing in it
        var identity = propose.Tests.ShouldHaveSingleItem();
        identity.Name.ShouldBe("Proposing an appointment/holds the slot");
        identity.Model.Act.ShouldBeNull();
        identity.Model.Outcomes.ShouldBeEmpty();

        // And the import lowers it to the curated model `bobcat import-event-model` writes from. The import segments a
        // board by its commands and read models: it names an automation after its command, and a translation with no
        // command and a query over a copy of another slice's read model have nothing to anchor a slice on there
        var curated = EmlangImport.ToCurated(board, "CritterCrush").Model;
        curated.Slices.Select(x => $"{x.Name} [{x.Pattern}]").ShouldBe([
            "ProposeAppointment [Command]", "ConfirmAppointment [Command]", "AppointmentsCalendar [View]", "SendReminder [Automation]"
        ]);
        var curatedPropose = curated.Slices[0];
        curatedPropose.Chapter.ShouldBe("BookingAppointments");
        curatedPropose.Command.ShouldBe("ProposeAppointment");
        curatedPropose.Events.ShouldBe(["AppointmentProposed", "SlotHeld"]);
        var curatedField = curatedPropose.Elements["ProposeAppointment"].DeclaredFields["AppointmentId"];
        curatedField.Identity.ShouldBeTrue();
        curatedField.Tag.ShouldBe("AppointmentId");
    }

    // The commands

    private static IHostBuilder hostBuilder() => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.ServiceName = "emspec-6007";
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RenameThingHandler));
        });

    private static async Task<(bool Succeeded, string Output)> runAsync<TInput>(JasperFxAsyncCommand<TInput> command, TInput input)
    {
        var output = new StringWriter();
        var original = Console.Out;
        Console.SetOut(output);
        try
        {
            var succeeded = await command.Execute(input);
            return (succeeded, output.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public async Task event_model_format_emspec_writes_the_file_to_event_model_emspec_json_by_default()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"emspec-6007-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, EventModelInput.DefaultEmSpecFile);

        var input = new EventModelInput { HostBuilder = hostBuilder(), FormatFlag = "emspec", OutputFlag = path };
        var (succeeded, output) = await runAsync(new EventModelCommand(), input);

        try
        {
            succeeded.ShouldBeTrue(output);
            output.ShouldContain("as EM Spec JSON to");
            var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            Directory.GetFiles(directory).Select(Path.GetFileName).ShouldBe([EventModelInput.DefaultEmSpecFile]);

            // The derived slice: code behind it, so done; its handler's record types give it its fields. The returned
            // ThingRenamed is a published message to Wolverine, not an emitted event, and published messages are not carried
            var renameThing = slice(JsonNode.Parse(json)!.AsObject(), "RenameThing");
            renameThing["sliceType"]!.GetValue<string>().ShouldBe("STATE_CHANGE");
            renameThing["status"]!.GetValue<string>().ShouldBe("Done");
            titles(renameThing, "commands").ShouldBe(["RenameThing"]);
            titles(renameThing, "events").ShouldBeEmpty();
            element(renameThing, "commands", "RenameThing")["fields"]!.AsArray().Select(x => $"{x!["name"]}:{x["type"]}")
                .ShouldBe(["Id:UUID", "Name:String"]);

            errorsAgainstTheSchema(withoutTheExtensions(json)).ShouldBeEmpty();
            EventModelersJsonReader.Read(json).Chapters.Select(x => x.Name).ShouldBe(["RenameThing"]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task format_emspec_does_not_go_with_url_or_json()
    {
        var (succeeded, output) = await runAsync(new EventModelCommand(),
            new EventModelInput { FormatFlag = "emspec", UrlFlag = "http://localhost:5525" });
        succeeded.ShouldBeFalse();
        output.ShouldContain("--url does not go with --format emspec");

        (succeeded, output) = await runAsync(new EventModelCommand(),
            new EventModelInput { FormatFlag = "EmSpec", JsonFlag = "model.json" });
        succeeded.ShouldBeFalse();
        output.ShouldContain("name the EM Spec file with --output");

        (succeeded, output) = await runAsync(new EventModelCommand(), new EventModelInput { FormatFlag = "yaml" });
        succeeded.ShouldBeFalse();
        output.ShouldContain("--format emspec");
    }

    [Fact]
    public void output_names_the_emspec_file()
    {
        new EventModelInput { FormatFlag = "emspec" }.ResolveEmSpecPath().ShouldBe(EventModelInput.DefaultEmSpecFile);
        new EventModelInput { FormatFlag = "EMSPEC", OutputFlag = "docs/config.json" }.ResolveEmSpecPath().ShouldBe("docs/config.json");
    }

    [Fact]
    public async Task describe_event_model_emspec_prints_the_json_instead_of_the_report()
    {
        var input = new DescribeEventModelInput { HostBuilder = hostBuilder(), EmSpecFlag = true };
        var (succeeded, output) = await runAsync(new DescribeEventModelCommand(), input);

        succeeded.ShouldBeTrue(output);
        // GH-6084: the host logs to standard error while an export is on standard output (Bug_6084_describe_event_model_export_alone)
        // GH-6522: the console writes the platform's line endings, \r\n on Windows
        output = output.ReplaceLineEndings("\n");
        var json = output[output.IndexOf("{\n", StringComparison.Ordinal)..];
        var export = JsonNode.Parse(json)!.AsObject();
        titles(slice(export, "RenameThing"), "commands").ShouldBe(["RenameThing"]);
        output.ShouldNotContain("Event Model 'emspec-6007'");
    }

    [Fact]
    public async Task describe_event_model_emspec_honours_the_report_filters_and_refuses_mermaid_beside_it()
    {
        var (succeeded, output) = await runAsync(new DescribeEventModelCommand(),
            new DescribeEventModelInput { HostBuilder = hostBuilder(), EmSpecFlag = true, ChapterFlag = "Nowhere" });
        succeeded.ShouldBeTrue(output);
        output.ShouldNotContain("RenameThing");

        (succeeded, output) = await runAsync(new DescribeEventModelCommand(),
            new DescribeEventModelInput { EmSpecFlag = true, MermaidFlag = true });
        succeeded.ShouldBeFalse();
        output.ShouldContain("pass one of them");
    }
}
